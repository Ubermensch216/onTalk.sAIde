using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.Storage;

public enum ChannelIngestStatus
{
    NotSpecialChannel,
    Applied,
    DuplicateIgnored,
    StaleRevisionIgnored,
    Rejected,
}

public sealed record ChannelIngestResult(
    ChannelIngestStatus Status,
    ChannelPacketType? PacketType,
    string? ChannelId,
    string? ChannelName,
    string? TargetId,
    string Summary,
    string Error = "");

public sealed record ChannelRescanSummary(
    int FoundNotes,
    int AppliedCount,
    int RejectedCount,
    IReadOnlyList<string> Errors);

public sealed partial class ProfileStore
{
    public ChannelUserProfile GetChannelUserProfile()
    {
        using var cmd = Command("SELECT name, title, org_json FROM sc_profile WHERE id = 1");
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return new ChannelUserProfile(LoginId, "", "", []);
        var org = JsonSerializer.Deserialize<List<string>>(r.GetString(2)) ?? [];
        return new ChannelUserProfile(LoginId, r.GetString(0), r.GetString(1), org);
    }

    public void SaveChannelUserProfile(string name, string title, IReadOnlyList<string> organization, DateTimeOffset at)
    {
        using var cmd = Command("""
            INSERT INTO sc_profile (id, name, title, org_json, updated_at)
            VALUES (1, $name, $title, $org, $at)
            ON CONFLICT(id) DO UPDATE SET name = $name, title = $title, org_json = $org, updated_at = $at
            """,
            ("$name", name.Trim()),
            ("$title", title.Trim()),
            ("$org", JsonSerializer.Serialize(organization.Select(o => o.Trim()).Where(o => o.Length > 0).ToList())),
            ("$at", at.ToString("O")));
        cmd.ExecuteNonQuery();
    }

    /// <summary>온톡 조직도에서 관찰한 직원을 캐시해 접힌 부서 직원도 채널 참여자 검색에서 찾을 수 있게 한다.</summary>
    public void MergeOrgCache(IEnumerable<ContactPerson> people, DateTimeOffset observedAt)
    {
        var list = people.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
        if (list.Count == 0) return;
        using var tx = _db.BeginTransaction();
        foreach (var p in list)
        {
            using var cmd = Command("""
                INSERT INTO sc_org_cache (display_identity, name, title, org_json, observed_at)
                VALUES ($id, $name, $title, $org, $at)
                ON CONFLICT(display_identity) DO UPDATE SET
                    name = $name, title = $title, org_json = $org, observed_at = $at
                """,
                ("$id", p.DisplayIdentity),
                ("$name", p.Name),
                ("$title", p.Title),
                ("$org", JsonSerializer.Serialize(p.Organization)),
                ("$at", observedAt.ToString("O")));
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<ContactPerson> GetOrgCache()
    {
        var list = new List<ContactPerson>();
        using var cmd = Command("SELECT display_identity, name, title, org_json, observed_at FROM sc_org_cache ORDER BY name, title");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var org = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [];
            list.Add(new ContactPerson("cache:" + r.GetString(0), r.GetString(1), r.GetString(2), org)
            {
                DirectoryObservedAt = DateTimeOffset.Parse(r.GetString(4)),
            });
        }
        return list;
    }

    public void SaveChannel(SpecialChannel channel)
    {
        using var tx = _db.BeginTransaction();
        SaveChannelCore(tx, channel);
        tx.Commit();
    }

    private void SaveChannelCore(SqliteTransaction tx, SpecialChannel channel)
    {
        using (var cmd = Command("""
            INSERT INTO sc_channel (id, short_id, name, description, status, revision, key_version, key_bytes,
                                    creator_login_id, creator_identity, creator_name, created_at, updated_at)
            VALUES ($id, $shortId, $name, $desc, $status, $rev, $kv, $key, $cl, $ci, $cn, $cat, $uat)
            ON CONFLICT(id) DO UPDATE SET
                short_id = $shortId, name = $name, description = $desc, status = $status,
                revision = $rev, key_version = $kv, key_bytes = $key, updated_at = $uat
            """,
            ("$id", channel.Id),
            ("$shortId", channel.ShortId),
            ("$name", channel.Name),
            ("$desc", channel.Description),
            ("$status", channel.Status.ToString()),
            ("$rev", channel.Revision),
            ("$kv", channel.KeyVersion),
            ("$key", channel.Key),
            ("$cl", channel.CreatorLoginId),
            ("$ci", channel.CreatorIdentity),
            ("$cn", channel.CreatorName),
            ("$cat", channel.CreatedAt.ToString("O")),
            ("$uat", channel.UpdatedAt.ToString("O"))))
        {
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }

        using (var kcmd = Command("""
            INSERT INTO sc_channel_key (channel_id, key_version, key_bytes)
            VALUES ($id, $kv, $key)
            ON CONFLICT(channel_id, key_version) DO UPDATE SET key_bytes = $key
            """,
            ("$id", channel.Id), ("$kv", channel.KeyVersion), ("$key", channel.Key)))
        {
            kcmd.Transaction = tx;
            kcmd.ExecuteNonQuery();
        }

        using (var del = Command("DELETE FROM sc_member WHERE channel_id = $id", ("$id", channel.Id)))
        {
            del.Transaction = tx;
            del.ExecuteNonQuery();
        }

        foreach (var m in channel.Members)
        {
            using var ins = Command("""
                INSERT INTO sc_member (channel_id, display_identity, login_id, name, title, org_json, role_flags, is_creator, active)
                VALUES ($cid, $di, $lid, $name, $title, $org, $roles, $creator, $active)
                """,
                ("$cid", channel.Id),
                ("$di", m.DisplayIdentity),
                ("$lid", m.LoginId),
                ("$name", m.Name),
                ("$title", m.Title),
                ("$org", JsonSerializer.Serialize(m.Organization)),
                ("$roles", (int)m.Roles),
                ("$creator", m.IsCreator ? 1 : 0),
                ("$active", m.Active ? 1 : 0));
            ins.Transaction = tx;
            ins.ExecuteNonQuery();
        }
    }

    public List<SpecialChannel> GetChannels(bool includeDeleted = false)
    {
        var where = includeDeleted ? "" : "WHERE status != 'Deleted'";
        var list = new List<SpecialChannel>();
        using (var cmd = Command($"""
            SELECT id, name, description, status, revision, key_version, key_bytes,
                   creator_login_id, creator_identity, creator_name, created_at, updated_at
            FROM sc_channel {where}
            ORDER BY CASE status WHEN 'Active' THEN 0 WHEN 'Archived' THEN 1 ELSE 2 END, updated_at DESC
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                list.Add(ReadChannelRow(r));
            }
        }
        for (var i = 0; i < list.Count; i++)
        {
            list[i] = list[i] with { Members = GetChannelMembers(list[i].Id) };
        }
        return list;
    }

    public SpecialChannel? GetChannel(string channelId)
    {
        using var cmd = Command("""
            SELECT id, name, description, status, revision, key_version, key_bytes,
                   creator_login_id, creator_identity, creator_name, created_at, updated_at
            FROM sc_channel WHERE id = $id
            """, ("$id", channelId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var ch = ReadChannelRow(r);
        r.Close();
        return ch with { Members = GetChannelMembers(ch.Id) };
    }

    public SpecialChannel? FindChannelByShortId(string shortId)
    {
        using var cmd = Command("SELECT id FROM sc_channel WHERE short_id = $s LIMIT 1", ("$s", shortId.ToUpperInvariant()));
        return cmd.ExecuteScalar() is string id ? GetChannel(id) : null;
    }

    public byte[]? ResolveChannelKeyByShortId(string shortId, ushort keyVersion)
    {
        using var cmd = Command("""
            SELECT k.key_bytes
            FROM sc_channel_key k
            JOIN sc_channel c ON c.id = k.channel_id
            WHERE c.short_id = $s AND k.key_version = $kv
            LIMIT 1
            """, ("$s", shortId.ToUpperInvariant()), ("$kv", (int)keyVersion));
        return cmd.ExecuteScalar() as byte[];
    }

    private SpecialChannel ReadChannelRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        Name: r.GetString(1),
        Description: r.GetString(2),
        Status: Enum.Parse<ChannelStatus>(r.GetString(3)),
        Revision: r.GetInt32(4),
        KeyVersion: r.GetInt32(5),
        Key: (byte[])r[6],
        CreatorLoginId: r.GetString(7),
        CreatorIdentity: r.GetString(8),
        CreatorName: r.GetString(9),
        CreatedAt: DateTimeOffset.Parse(r.GetString(10)),
        UpdatedAt: DateTimeOffset.Parse(r.GetString(11)),
        Members: []);

    private List<ChannelMember> GetChannelMembers(string channelId)
    {
        var list = new List<ChannelMember>();
        using var cmd = Command("""
            SELECT display_identity, login_id, name, title, org_json, role_flags, is_creator, active
            FROM sc_member WHERE channel_id = $id
            ORDER BY is_creator DESC, role_flags DESC, name
            """, ("$id", channelId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var org = JsonSerializer.Deserialize<List<string>>(r.GetString(4)) ?? [];
            list.Add(new ChannelMember(
                channelId,
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                org,
                (ChannelRole)r.GetInt32(5),
                r.GetInt32(6) != 0,
                r.GetInt32(7) != 0));
        }
        return list;
    }

    public void SaveDirective(ChannelDirective directive)
    {
        using var tx = _db.BeginTransaction();
        SaveDirectiveCore(tx, directive);
        tx.Commit();
    }

    private void SaveDirectiveCore(SqliteTransaction tx, ChannelDirective d)
    {
        using (var cmd = Command("""
            INSERT INTO sc_directive (id, channel_id, director_identity, director_login_id, director_name,
                                      title, content, priority, due_at, status, sync_state, revision,
                                      targets_json, attachments_json, created_at, updated_at)
            VALUES ($id, $cid, $di, $dl, $dn, $tt, $ct, $pr, $du, $st, $ss, $rv, $tg, $af, $cat, $uat)
            ON CONFLICT(id) DO UPDATE SET
                title = $tt, content = $ct, priority = $pr, due_at = $du, status = $st,
                sync_state = $ss, revision = $rv, targets_json = $tg, attachments_json = $af, updated_at = $uat
            """,
            ("$id", d.Id),
            ("$cid", d.ChannelId),
            ("$di", d.DirectorIdentity),
            ("$dl", d.DirectorLoginId),
            ("$dn", d.DirectorName),
            ("$tt", d.Title),
            ("$ct", d.Content),
            ("$pr", d.Priority.ToString()),
            ("$du", d.DueAt?.ToString("O")),
            ("$st", d.Status.ToString()),
            ("$ss", d.SyncState.ToString()),
            ("$rv", d.Revision),
            ("$tg", JsonSerializer.Serialize(d.TargetReporterIdentities)),
            ("$af", JsonSerializer.Serialize(d.Attachments)),
            ("$cat", d.CreatedAt.ToString("O")),
            ("$uat", d.UpdatedAt.ToString("O"))))
        {
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
        UpsertAttachmentMetasCore(tx, "Directive", d.Id, d.ChannelId, d.Attachments);
    }

    public void UpdateDirectiveSyncState(string directiveId, SyncState state, DateTimeOffset at)
    {
        using var cmd = Command(
            "UPDATE sc_directive SET sync_state = $st, updated_at = $at WHERE id = $id",
            ("$st", state.ToString()), ("$at", at.ToString("O")), ("$id", directiveId));
        cmd.ExecuteNonQuery();
    }

    public List<ChannelDirective> GetDirectives(string channelId)
    {
        var list = new List<ChannelDirective>();
        using var cmd = Command("""
            SELECT id, channel_id, director_identity, director_login_id, director_name,
                   title, content, priority, due_at, status, sync_state, revision,
                   targets_json, attachments_json, created_at, updated_at
            FROM sc_directive WHERE channel_id = $cid
            ORDER BY CASE status WHEN 'Open' THEN 0 WHEN 'Draft' THEN 1 WHEN 'Closed' THEN 2 ELSE 3 END,
                     created_at DESC
            """, ("$cid", channelId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadDirectiveRow(r));
        return list;
    }

    public ChannelDirective? GetDirective(string directiveId)
    {
        using var cmd = Command("""
            SELECT id, channel_id, director_identity, director_login_id, director_name,
                   title, content, priority, due_at, status, sync_state, revision,
                   targets_json, attachments_json, created_at, updated_at
            FROM sc_directive WHERE id = $id
            """, ("$id", directiveId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDirectiveRow(r) : null;
    }

    private static ChannelDirective ReadDirectiveRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ChannelId: r.GetString(1),
        DirectorIdentity: r.GetString(2),
        DirectorLoginId: r.GetString(3),
        DirectorName: r.GetString(4),
        Title: r.GetString(5),
        Content: r.GetString(6),
        Priority: Enum.Parse<DirectivePriority>(r.GetString(7)),
        DueAt: r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8)),
        Status: Enum.Parse<DirectiveStatus>(r.GetString(9)),
        SyncState: Enum.Parse<SyncState>(r.GetString(10)),
        Revision: r.GetInt32(11),
        TargetReporterIdentities: JsonSerializer.Deserialize<List<string>>(r.GetString(12)) ?? [],
        Attachments: JsonSerializer.Deserialize<List<ChannelAttachmentMeta>>(r.GetString(13)) ?? [],
        CreatedAt: DateTimeOffset.Parse(r.GetString(14)),
        UpdatedAt: DateTimeOffset.Parse(r.GetString(15)));

    public void SaveReport(ChannelReport report)
    {
        using var tx = _db.BeginTransaction();
        SaveReportCore(tx, report);
        tx.Commit();
    }

    private void SaveReportCore(SqliteTransaction tx, ChannelReport rp)
    {
        using (var cmd = Command("""
            INSERT INTO sc_report (id, directive_id, channel_id, reporter_identity, reporter_login_id,
                                   reporter_name, reporter_title, reporter_org, status, result_text,
                                   review_comment, sync_state, revision, attachments_json,
                                   read_at, submitted_at, reviewed_at, updated_at)
            VALUES ($id, $did, $cid, $ri, $rl, $rn, $rt, $ro, $st, $tx, $rc, $ss, $rv, $af, $ra, $sa, $rva, $uat)
            ON CONFLICT(id) DO UPDATE SET
                reporter_login_id = CASE WHEN $rl != '' THEN $rl ELSE reporter_login_id END,
                reporter_name = $rn, reporter_title = $rt, reporter_org = $ro,
                status = $st, result_text = $tx, review_comment = $rc, sync_state = $ss,
                revision = $rv, attachments_json = $af,
                read_at = COALESCE($ra, read_at),
                submitted_at = COALESCE($sa, submitted_at),
                reviewed_at = COALESCE($rva, reviewed_at),
                updated_at = $uat
            """,
            ("$id", rp.Id),
            ("$did", rp.DirectiveId),
            ("$cid", rp.ChannelId),
            ("$ri", rp.ReporterIdentity),
            ("$rl", rp.ReporterLoginId),
            ("$rn", rp.ReporterName),
            ("$rt", rp.ReporterTitle),
            ("$ro", rp.ReporterOrg),
            ("$st", rp.Status.ToString()),
            ("$tx", rp.ResultText),
            ("$rc", rp.ReviewComment),
            ("$ss", rp.SyncState.ToString()),
            ("$rv", rp.Revision),
            ("$af", JsonSerializer.Serialize(rp.Attachments)),
            ("$ra", rp.ReadAt?.ToString("O")),
            ("$sa", rp.SubmittedAt?.ToString("O")),
            ("$rva", rp.ReviewedAt?.ToString("O")),
            ("$uat", rp.UpdatedAt.ToString("O"))))
        {
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
        UpsertAttachmentMetasCore(tx, "Report", rp.Id, rp.ChannelId, rp.Attachments);
    }

    public void UpdateReportSyncState(string reportId, SyncState state, DateTimeOffset at)
    {
        using var cmd = Command(
            "UPDATE sc_report SET sync_state = $st, updated_at = $at WHERE id = $id",
            ("$st", state.ToString()), ("$at", at.ToString("O")), ("$id", reportId));
        cmd.ExecuteNonQuery();
    }

    public List<ChannelReport> GetReports(string channelId)
    {
        var list = new List<ChannelReport>();
        using var cmd = Command("""
            SELECT id, directive_id, channel_id, reporter_identity, reporter_login_id,
                   reporter_name, reporter_title, reporter_org, status, result_text,
                   review_comment, sync_state, revision, attachments_json,
                   read_at, submitted_at, reviewed_at, updated_at
            FROM sc_report WHERE channel_id = $cid
            ORDER BY updated_at DESC
            """, ("$cid", channelId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadReportRow(r));
        return list;
    }

    public List<ChannelReport> GetReportsForDirective(string directiveId)
    {
        var list = new List<ChannelReport>();
        using var cmd = Command("""
            SELECT id, directive_id, channel_id, reporter_identity, reporter_login_id,
                   reporter_name, reporter_title, reporter_org, status, result_text,
                   review_comment, sync_state, revision, attachments_json,
                   read_at, submitted_at, reviewed_at, updated_at
            FROM sc_report WHERE directive_id = $did
            ORDER BY reporter_name
            """, ("$did", directiveId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadReportRow(r));
        return list;
    }

    public ChannelReport? GetReport(string reportId)
    {
        using var cmd = Command("""
            SELECT id, directive_id, channel_id, reporter_identity, reporter_login_id,
                   reporter_name, reporter_title, reporter_org, status, result_text,
                   review_comment, sync_state, revision, attachments_json,
                   read_at, submitted_at, reviewed_at, updated_at
            FROM sc_report WHERE id = $id
            """, ("$id", reportId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadReportRow(r) : null;
    }

    private static ChannelReport ReadReportRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        DirectiveId: r.GetString(1),
        ChannelId: r.GetString(2),
        ReporterIdentity: r.GetString(3),
        ReporterLoginId: r.GetString(4),
        ReporterName: r.GetString(5),
        ReporterTitle: r.GetString(6),
        ReporterOrg: r.GetString(7),
        Status: Enum.Parse<ReportStatus>(r.GetString(8)),
        ResultText: r.GetString(9),
        ReviewComment: r.GetString(10),
        SyncState: Enum.Parse<SyncState>(r.GetString(11)),
        Revision: r.GetInt32(12),
        Attachments: JsonSerializer.Deserialize<List<ChannelAttachmentMeta>>(r.GetString(13)) ?? [],
        ReadAt: r.IsDBNull(14) ? null : DateTimeOffset.Parse(r.GetString(14)),
        SubmittedAt: r.IsDBNull(15) ? null : DateTimeOffset.Parse(r.GetString(15)),
        ReviewedAt: r.IsDBNull(16) ? null : DateTimeOffset.Parse(r.GetString(16)),
        UpdatedAt: DateTimeOffset.Parse(r.GetString(17)));

    private void UpsertAttachmentMetasCore(
        SqliteTransaction tx,
        string ownerType,
        string ownerId,
        string channelId,
        IReadOnlyList<ChannelAttachmentMeta> metas)
    {
        foreach (var meta in metas)
        {
            using var cmd = Command("""
                INSERT INTO sc_attachment (owner_type, owner_id, channel_id, file_name, expected_size, expected_sha256)
                VALUES ($ot, $oid, $cid, $fn, $sz, $hash)
                ON CONFLICT(owner_type, owner_id, file_name) DO UPDATE SET
                    expected_size = $sz, expected_sha256 = $hash
                """,
                ("$ot", ownerType), ("$oid", ownerId), ("$cid", channelId),
                ("$fn", meta.FileName), ("$sz", meta.Size), ("$hash", meta.Sha256));
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
    }

    public List<ChannelAttachmentRecord> GetChannelAttachments(string ownerType, string ownerId)
    {
        var list = new List<ChannelAttachmentRecord>();
        using var cmd = Command("""
            SELECT id, owner_type, owner_id, channel_id, file_name, expected_size, expected_sha256, note_attachment_id, stored
            FROM sc_attachment WHERE owner_type = $ot AND owner_id = $oid ORDER BY id
            """, ("$ot", ownerType), ("$oid", ownerId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ChannelAttachmentRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetInt64(5), r.GetString(6),
                r.IsDBNull(7) ? null : r.GetInt64(7),
                r.GetInt32(8) != 0));
        }
        return list;
    }

    /// <summary>
    /// 스페셜 채널 첨부파일을 로컬 AES-GCM 저장소에 암호화 보관한다.
    /// 패킷에 기대 해시(expected_sha256)가 기록되어 있으면 일치 여부를 검증한다.
    /// </summary>
    public ChannelAttachmentRecord StoreChannelAttachment(long scAttachmentId, byte[] data, bool verifyExpectedHash = true)
    {
        if (data.LongLength > MaxFileBytes)
            throw new InvalidOperationException($"{MaxFileBytes / 1024 / 1024}MB를 넘는 파일은 보관하지 않습니다.");

        string expectedHash;
        using (var find = Command("SELECT expected_sha256 FROM sc_attachment WHERE id = $id", ("$id", scAttachmentId)))
        {
            if (find.ExecuteScalar() is not string h)
                throw new InvalidOperationException("첨부 기록을 찾지 못했습니다.");
            expectedHash = h;
        }

        var actualHash = Convert.ToHexString(SHA256.HashData(data));
        if (verifyExpectedHash && !string.IsNullOrWhiteSpace(expectedHash) &&
            !string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("가져온 파일이 발송된 첨부파일(SHA-256)과 일치하지 않습니다.");
        }

        var path = BlobPath(actualHash);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(_filesDir);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var cipher = new byte[data.Length];
            var tag = new byte[TagSize];
            using (var aes = new AesGcm(_fileKey, TagSize))
            {
                aes.Encrypt(nonce, data, cipher, tag);
            }
            var temp = path + ".tmp";
            using (var stream = File.Create(temp))
            {
                stream.Write(nonce);
                stream.Write(tag);
                stream.Write(cipher);
            }
            File.Move(temp, path, overwrite: true);
        }

        using (var upd = Command(
            "UPDATE sc_attachment SET stored_sha256 = $hash, stored = 1 WHERE id = $id",
            ("$hash", actualHash), ("$id", scAttachmentId)))
        {
            upd.ExecuteNonQuery();
        }

        using var sel = Command("""
            SELECT id, owner_type, owner_id, channel_id, file_name, expected_size, expected_sha256, note_attachment_id, stored
            FROM sc_attachment WHERE id = $id
            """, ("$id", scAttachmentId));
        using var r = sel.ExecuteReader();
        r.Read();
        return new ChannelAttachmentRecord(
            r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetString(4), r.GetInt64(5), r.GetString(6),
            r.IsDBNull(7) ? null : r.GetInt64(7),
            r.GetInt32(8) != 0);
    }

    public byte[] ReadChannelAttachment(long scAttachmentId)
    {
        string? hash;
        using (var cmd = Command("SELECT stored_sha256 FROM sc_attachment WHERE id = $id AND stored = 1", ("$id", scAttachmentId)))
        {
            hash = cmd.ExecuteScalar() as string;
        }
        if (string.IsNullOrWhiteSpace(hash))
            throw new InvalidOperationException("아직 보관하지 않은 첨부파일입니다.");
        var path = BlobPath(hash);
        if (!File.Exists(path))
            throw new InvalidDataException("보관 파일이 없습니다.");
        var raw = File.ReadAllBytes(path);
        if (raw.Length < NonceSize + TagSize)
            throw new InvalidDataException("보관 파일이 손상되었습니다.");
        var data = new byte[raw.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(_fileKey, TagSize);
            aes.Decrypt(raw.AsSpan(0, NonceSize), raw.AsSpan(NonceSize + TagSize), raw.AsSpan(NonceSize, TagSize), data);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("보관 파일이 손상되었거나 바뀌었습니다.", ex);
        }
        return Convert.ToHexString(SHA256.HashData(data)) == hash
            ? data
            : throw new InvalidDataException("보관 파일의 내용이 기록과 다릅니다.");
    }

    public bool IsPacketProcessed(string msgId)
    {
        using var cmd = Command("SELECT 1 FROM sc_packet_log WHERE msg_id = $id LIMIT 1", ("$id", msgId));
        return cmd.ExecuteScalar() is not null;
    }

    public void RecordPacketSent(string msgId, string channelId, ChannelPacketType type, DateTimeOffset at)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO sc_packet_log (msg_id, channel_id, msg_type, direction, note_id, processed_at)
            VALUES ($id, $cid, $type, 'Sent', NULL, $at)
            """, ("$id", msgId), ("$cid", channelId), ("$type", type.ToString()), ("$at", at.ToString("O")));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 온톡 받은 쪽지 본문에서 스페셜 채널 암호화 패킷(SC1)을 복호화·검증하고 로컬 DB에 반영한다.
    /// 멱등성(msg_id), 발신자 교차 검증, 권한(RBAC) 및 관리자 최대 3명 제한, revision 순서를 모두 강제한다.
    /// </summary>
    public ChannelIngestResult IngestChannelPacket(
        string noteBody,
        string? observedSenderName,
        long? sourceNoteId,
        DateTimeOffset receivedAt,
        string? orgPassphrase = null)
    {
        var decoded = ChannelCrypto.Decode(noteBody, ResolveChannelKeyByShortId, orgPassphrase);
        if (decoded.Status == ChannelDecodeStatus.NotSpecialChannel)
            return new(ChannelIngestStatus.NotSpecialChannel, null, null, null, null, "");

        if (decoded.Status != ChannelDecodeStatus.Ok || decoded.Header is null || decoded.Json is null)
            return new(ChannelIngestStatus.Rejected, decoded.Header?.PacketType, null, null, null, "", decoded.Error);

        var type = decoded.Header.PacketType;
        return type switch
        {
            ChannelPacketType.ChannelSync => IngestChannelSync(decoded.Json, observedSenderName, sourceNoteId, receivedAt),
            ChannelPacketType.DirectiveUpsert => IngestDirectiveUpsert(decoded.Json, observedSenderName, sourceNoteId, receivedAt),
            ChannelPacketType.ReportSubmit => IngestReportSubmit(decoded.Json, observedSenderName, sourceNoteId, receivedAt),
            ChannelPacketType.ReportReview => IngestReportReview(decoded.Json, observedSenderName, sourceNoteId, receivedAt),
            _ => new(ChannelIngestStatus.Rejected, type, null, null, null, "", "지원하지 않는 패킷 유형입니다."),
        };
    }

    private ChannelIngestResult IngestChannelSync(string json, string? observedSenderName, long? sourceNoteId, DateTimeOffset at)
    {
        var payload = ChannelProtocol.DeserializePayload<ChannelSyncPayload>(json);
        if (payload is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, null, null, null, "", "채널 동기화 패킷 해석에 실패했습니다.");
        if (IsPacketProcessed(payload.MessageId))
            return new(ChannelIngestStatus.DuplicateIgnored, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, payload.ChannelId, "이미 반영된 채널 동기화 패킷입니다.");
        if (!ChannelProtocol.VerifySenderName(observedSenderName, payload.Sender))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, null, "", "온톡 발신자와 패킷 발신자 정보가 일치하지 않습니다.");

        byte[] keyBytes;
        try { keyBytes = Convert.FromBase64String(payload.KeyBase64); }
        catch (FormatException) { return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, null, "", "채널 키 형식이 잘못되었습니다."); }
        if (keyBytes.Length != ChannelCrypto.KeyLength)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, null, "", "채널 키 길이가 잘못되었습니다.");

        var members = payload.Members.Select(m => m.ToModel(payload.ChannelId)).ToList();
        var existing = GetChannel(payload.ChannelId);
        if (existing is not null)
        {
            if (payload.Revision < existing.Revision)
                return new(ChannelIngestStatus.StaleRevisionIgnored, ChannelPacketType.ChannelSync, payload.ChannelId, existing.Name, payload.ChannelId, "더 최신 채널 설정이 이미 반영되어 있습니다.");

            var actor = existing.Members.FirstOrDefault(m => m.Active && m.MatchesIdentity(payload.Sender.Identity));
            if (actor is null && !string.IsNullOrWhiteSpace(payload.Sender.LoginId))
                actor = existing.Members.FirstOrDefault(m => m.Active && m.MatchesIdentity(payload.Sender.LoginId));
            if (actor is null)
                return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, existing.Name, null, "", "채널 관리자가 아닌 발신자의 설정 변경 패킷입니다.");

            var authError = ChannelPermissions.ValidateMemberChangeAuthorization(actor, existing.Members, members);
            if (authError is not null)
                return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, existing.Name, null, "", authError);

            if ((ChannelStatus)payload.Status == ChannelStatus.Deleted && !ChannelPermissions.CanDeleteChannel(actor))
                return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, existing.Name, null, "", "채널 삭제는 개설자만 수행할 수 있습니다.");
        }
        else
        {
            var memberError = ChannelPermissions.ValidateMembers(members);
            if (memberError is not null)
                return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, null, "", memberError);
            var senderMember = members.FirstOrDefault(m => m.Active && (m.MatchesIdentity(payload.Sender.Identity) || (!string.IsNullOrWhiteSpace(payload.Sender.LoginId) && m.MatchesIdentity(payload.Sender.LoginId))));
            if (!ChannelPermissions.IsAdmin(senderMember))
                return new(ChannelIngestStatus.Rejected, ChannelPacketType.ChannelSync, payload.ChannelId, payload.Name, null, "", "관리자가 아닌 발신자의 채널 초대 패킷입니다.");
        }

        var channel = new SpecialChannel(
            payload.ChannelId,
            payload.Name,
            payload.Description,
            (ChannelStatus)payload.Status,
            payload.Revision,
            payload.KeyVersion,
            keyBytes,
            payload.CreatorLoginId,
            payload.CreatorIdentity,
            payload.CreatorName,
            payload.CreatedAt,
            payload.SentAt,
            members);

        using var tx = _db.BeginTransaction();
        SaveChannelCore(tx, channel);
        RecordPacketReceivedCore(tx, payload.MessageId, payload.ChannelId, ChannelPacketType.ChannelSync, sourceNoteId, at);
        tx.Commit();

        return new(ChannelIngestStatus.Applied, ChannelPacketType.ChannelSync, channel.Id, channel.Name, channel.Id,
            existing is null ? $"스페셜 채널 ‘{channel.Name}’에 초대되어 등록되었습니다." : $"스페셜 채널 ‘{channel.Name}’ 설정이 갱신되었습니다 (v{channel.Revision}).");
    }

    private ChannelIngestResult IngestDirectiveUpsert(string json, string? observedSenderName, long? sourceNoteId, DateTimeOffset at)
    {
        var payload = ChannelProtocol.DeserializePayload<DirectiveUpsertPayload>(json);
        if (payload is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.DirectiveUpsert, null, null, null, "", "지시 패킷 해석에 실패했습니다.");
        if (IsPacketProcessed(payload.MessageId))
            return new(ChannelIngestStatus.DuplicateIgnored, ChannelPacketType.DirectiveUpsert, payload.ChannelId, null, payload.DirectiveId, "이미 반영된 지시 패킷입니다.");
        if (!ChannelProtocol.VerifySenderName(observedSenderName, payload.Sender))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.DirectiveUpsert, payload.ChannelId, null, null, "", "온톡 발신자와 패킷 발신자 정보가 일치하지 않습니다.");

        var channel = GetChannel(payload.ChannelId);
        if (channel is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.DirectiveUpsert, payload.ChannelId, null, null, "", "등록되지 않은 채널의 지시입니다.");

        var actor = FindSenderMember(channel, payload.Sender);
        if (!ChannelPermissions.IsDirector(actor) && !ChannelPermissions.IsAdmin(actor))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.DirectiveUpsert, channel.Id, channel.Name, null, "", "지시 권한이 없는 참여자의 패킷입니다.");

        var existing = GetDirective(payload.DirectiveId);
        if (existing is not null && payload.Revision < existing.Revision)
            return new(ChannelIngestStatus.StaleRevisionIgnored, ChannelPacketType.DirectiveUpsert, channel.Id, channel.Name, payload.DirectiveId, "더 최신 지시 내용이 이미 반영되어 있습니다.");

        var directive = new ChannelDirective(
            payload.DirectiveId,
            channel.Id,
            actor!.DisplayIdentity,
            payload.Sender.LoginId,
            actor.Name,
            payload.Title,
            payload.Content,
            (DirectivePriority)payload.Priority,
            payload.DueAt,
            (DirectiveStatus)payload.Status,
            SyncState.Received,
            payload.Revision,
            payload.TargetReporters,
            payload.Attachments.Select(a => a.ToMeta()).ToList(),
            payload.CreatedAt,
            payload.SentAt);

        using var tx = _db.BeginTransaction();
        SaveDirectiveCore(tx, directive);
        RecordPacketReceivedCore(tx, payload.MessageId, channel.Id, ChannelPacketType.DirectiveUpsert, sourceNoteId, at);
        tx.Commit();

        return new(ChannelIngestStatus.Applied, ChannelPacketType.DirectiveUpsert, channel.Id, channel.Name, directive.Id,
            $"[{channel.Name}] 지시 ‘{directive.Title}’ ({directive.Status.ToKorean()})이(가) 반영되었습니다.");
    }

    private ChannelIngestResult IngestReportSubmit(string json, string? observedSenderName, long? sourceNoteId, DateTimeOffset at)
    {
        var payload = ChannelProtocol.DeserializePayload<ReportSubmitPayload>(json);
        if (payload is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, null, null, null, "", "보고 패킷 해석에 실패했습니다.");
        if (IsPacketProcessed(payload.MessageId))
            return new(ChannelIngestStatus.DuplicateIgnored, ChannelPacketType.ReportSubmit, payload.ChannelId, null, payload.DirectiveId, "이미 반영된 보고 패킷입니다.");
        if (!ChannelProtocol.VerifySenderName(observedSenderName, payload.Sender))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, payload.ChannelId, null, null, "", "온톡 발신자와 패킷 발신자 정보가 일치하지 않습니다.");

        var channel = GetChannel(payload.ChannelId);
        if (channel is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, payload.ChannelId, null, null, "", "등록되지 않은 채널의 보고입니다.");

        var directive = GetDirective(payload.DirectiveId);
        if (directive is null || directive.ChannelId != channel.Id)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, channel.Id, channel.Name, null, "", "해당 지시를 찾을 수 없습니다.");

        var reporter = FindSenderMember(channel, payload.Sender);
        if (reporter is null || !reporter.Roles.HasFlag(ChannelRole.Reporter) || !directive.TargetsReporter(reporter))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, channel.Id, channel.Name, null, "", "이 지시의 보고 대상자가 아닙니다.");

        var reportId = ChannelReport.BuildId(directive.Id, reporter.DisplayIdentity);
        var existing = GetReport(reportId);
        if (existing is not null && payload.Revision < existing.Revision)
            return new(ChannelIngestStatus.StaleRevisionIgnored, ChannelPacketType.ReportSubmit, channel.Id, channel.Name, reportId, "더 최신 보고가 이미 반영되어 있습니다.");

        var status = (ReportStatus)payload.Status;
        if (status is ReportStatus.Approved or ReportStatus.RevisionRequested)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportSubmit, channel.Id, channel.Name, null, "", "보고자는 승인/보완요청 상태를 직접 설정할 수 없습니다.");

        var report = new ChannelReport(
            reportId,
            directive.Id,
            channel.Id,
            reporter.DisplayIdentity,
            payload.Sender.LoginId,
            reporter.Name,
            reporter.Title,
            reporter.OrgLabel,
            status,
            payload.ResultText,
            existing?.ReviewComment ?? "",
            SyncState.Received,
            payload.Revision,
            payload.Attachments.Select(a => a.ToMeta()).ToList(),
            payload.ReadAt ?? existing?.ReadAt,
            payload.SubmittedAt ?? (status == ReportStatus.Submitted ? payload.SentAt : existing?.SubmittedAt),
            existing?.ReviewedAt,
            payload.SentAt);

        using var tx = _db.BeginTransaction();
        SaveReportCore(tx, report);
        RecordPacketReceivedCore(tx, payload.MessageId, channel.Id, ChannelPacketType.ReportSubmit, sourceNoteId, at);
        tx.Commit();

        return new(ChannelIngestStatus.Applied, ChannelPacketType.ReportSubmit, channel.Id, channel.Name, report.Id,
            $"[{channel.Name}] {reporter.Name}님의 처리 결과({status.ToKorean()})가 반영되었습니다.");
    }

    private ChannelIngestResult IngestReportReview(string json, string? observedSenderName, long? sourceNoteId, DateTimeOffset at)
    {
        var payload = ChannelProtocol.DeserializePayload<ReportReviewPayload>(json);
        if (payload is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, null, null, null, "", "검토 패킷 해석에 실패했습니다.");
        if (IsPacketProcessed(payload.MessageId))
            return new(ChannelIngestStatus.DuplicateIgnored, ChannelPacketType.ReportReview, payload.ChannelId, null, payload.DirectiveId, "이미 반영된 검토 패킷입니다.");
        if (!ChannelProtocol.VerifySenderName(observedSenderName, payload.Sender))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, payload.ChannelId, null, null, "", "온톡 발신자와 패킷 발신자 정보가 일치하지 않습니다.");

        var channel = GetChannel(payload.ChannelId);
        if (channel is null)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, payload.ChannelId, null, null, "", "등록되지 않은 채널의 검토입니다.");

        var directive = GetDirective(payload.DirectiveId);
        if (directive is null || directive.ChannelId != channel.Id)
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, channel.Id, channel.Name, null, "", "해당 지시를 찾을 수 없습니다.");

        var reviewer = FindSenderMember(channel, payload.Sender);
        if (!ChannelPermissions.CanReviewReport(reviewer, directive))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, channel.Id, channel.Name, null, "", "보고 검토 권한이 없는 발신자입니다.");

        var status = (ReportStatus)payload.Status;
        if (status is not (ReportStatus.Approved or ReportStatus.RevisionRequested))
            return new(ChannelIngestStatus.Rejected, ChannelPacketType.ReportReview, channel.Id, channel.Name, null, "", "검토 상태는 확인완료 또는 보완요청만 허용됩니다.");

        var reportId = ChannelReport.BuildId(directive.Id, payload.ReporterIdentity);
        var existing = GetReport(reportId);
        if (existing is not null && payload.Revision < existing.Revision)
            return new(ChannelIngestStatus.StaleRevisionIgnored, ChannelPacketType.ReportReview, channel.Id, channel.Name, reportId, "더 최신 검토가 이미 반영되어 있습니다.");

        var reporterMember = channel.FindMemberByIdentity(payload.ReporterIdentity);
        var updated = existing is not null
            ? existing with
            {
                Status = status,
                ReviewComment = payload.Comment,
                SyncState = SyncState.Received,
                Revision = payload.Revision,
                ReviewedAt = payload.SentAt,
                UpdatedAt = payload.SentAt,
            }
            : new ChannelReport(
                reportId,
                directive.Id,
                channel.Id,
                payload.ReporterIdentity,
                reporterMember?.LoginId ?? "",
                reporterMember?.Name ?? payload.ReporterIdentity,
                reporterMember?.Title ?? "",
                reporterMember?.OrgLabel ?? "",
                status,
                "",
                payload.Comment,
                SyncState.Received,
                payload.Revision,
                [],
                null,
                null,
                payload.SentAt,
                payload.SentAt);

        using var tx = _db.BeginTransaction();
        SaveReportCore(tx, updated);
        RecordPacketReceivedCore(tx, payload.MessageId, channel.Id, ChannelPacketType.ReportReview, sourceNoteId, at);
        tx.Commit();

        return new(ChannelIngestStatus.Applied, ChannelPacketType.ReportReview, channel.Id, channel.Name, updated.Id,
            $"[{channel.Name}] 지시 ‘{directive.Title}’ 검토 결과({status.ToKorean()})가 반영되었습니다.");
    }

    private static ChannelMember? FindSenderMember(SpecialChannel channel, PacketSender sender)
    {
        var byId = channel.Members.FirstOrDefault(m => m.Active && m.MatchesIdentity(sender.Identity));
        if (byId is not null) return byId;
        if (!string.IsNullOrWhiteSpace(sender.LoginId))
        {
            var byLogin = channel.Members.FirstOrDefault(m => m.Active && m.MatchesIdentity(sender.LoginId));
            if (byLogin is not null) return byLogin;
        }
        return channel.Members.FirstOrDefault(m =>
            m.Active &&
            string.Equals(m.Name.Trim(), sender.Name.Trim(), StringComparison.Ordinal) &&
            string.Equals(m.Title.Trim(), sender.Title.Trim(), StringComparison.Ordinal) &&
            m.Organization.SequenceEqual(sender.Organization, StringComparer.Ordinal));
    }

    private void RecordPacketReceivedCore(
        SqliteTransaction tx,
        string msgId,
        string channelId,
        ChannelPacketType type,
        long? sourceNoteId,
        DateTimeOffset at)
    {
        using var cmd = Command("""
            INSERT OR IGNORE INTO sc_packet_log (msg_id, channel_id, msg_type, direction, note_id, processed_at)
            VALUES ($id, $cid, $type, 'Received', $nid, $at)
            """,
            ("$id", msgId), ("$cid", channelId), ("$type", type.ToString()),
            ("$nid", sourceNoteId), ("$at", at.ToString("O")));
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 로컬 보관함(note 테이블)에 이미 저장된 모든 스페셜 채널 쪽지([SC1:])를
    /// 의존 순서(CH_SYNC → DIR_UPSERT → RPT_SUBMIT → RPT_REVIEW)대로 재스캔해 복호화·반영한다.
    /// 구버전에서 열어둔 쪽지나, 지시 쪽지를 초대 쪽지보다 먼저 열어둔 역순 상황을 자동 복구한다.
    /// </summary>
    public ChannelRescanSummary RescanStoredNotesForChannels(DateTimeOffset at, string? orgPassphrase = null)
    {
        var candidates = new List<(long NoteId, string SenderName, string Body, int Order)>();
        using (var cmd = Command("SELECT id, sender_name, body FROM note WHERE body LIKE '%[SC1:%' ORDER BY id ASC"))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var id = r.GetInt64(0);
                var sender = r.GetString(1);
                var body = r.GetString(2);
                var order = ChannelCrypto.TryParseHeader(body, out var hdr) && hdr is not null
                    ? hdr.PacketType switch
                    {
                        ChannelPacketType.ChannelSync => 0,
                        ChannelPacketType.DirectiveUpsert => 1,
                        ChannelPacketType.ReportSubmit => 2,
                        ChannelPacketType.ReportReview => 3,
                        _ => 4,
                    }
                    : 5;
                candidates.Add((id, sender, body, order));
            }
        }

        var applied = 0;
        var rejected = 0;
        var errors = new List<string>();
        foreach (var item in candidates.OrderBy(c => c.Order).ThenBy(c => c.NoteId))
        {
            var res = IngestChannelPacket(item.Body, item.SenderName, item.NoteId, at, orgPassphrase);
            if (res.Status == ChannelIngestStatus.Applied)
            {
                applied++;
            }
            else if (res.Status == ChannelIngestStatus.Rejected)
            {
                rejected++;
                if (!string.IsNullOrWhiteSpace(res.Error) && !errors.Contains(res.Error))
                    errors.Add(res.Error);
            }
        }
        return new ChannelRescanSummary(candidates.Count, applied, rejected, errors);
    }

    /// <summary>내게 처리·확인이 필요한 스페셜 채널 항목 수(보고자: 미확인/보완요청 지시, 지시자: 미검토 보고).</summary>
    public int CountChannelActionItems(ChannelUserProfile me)
    {
        var total = 0;
        foreach (var ch in GetChannels().Where(c => c.Status == ChannelStatus.Active))
        {
            total += CountChannelActionItemsForChannel(ch, me);
        }
        return total;
    }

    public int CountChannelActionItemsForChannel(SpecialChannel ch, ChannelUserProfile me)
    {
        var member = ch.FindMember(me);
        if (member is null) return 0;
        var directives = GetDirectives(ch.Id).Where(d => d.Status == DirectiveStatus.Open).ToList();
        if (directives.Count == 0) return 0;
        var reports = GetReports(ch.Id);
        var count = 0;

        if (ChannelPermissions.IsReporter(member))
        {
            foreach (var d in directives.Where(d => d.TargetsReporter(member)))
            {
                var r = reports.FirstOrDefault(x => x.DirectiveId == d.Id && member.MatchesIdentity(x.ReporterIdentity));
                if (r is null || r.Status is ReportStatus.Unread or ReportStatus.Read or ReportStatus.RevisionRequested)
                    count++;
            }
        }
        if (ChannelPermissions.IsDirector(member))
        {
            foreach (var d in directives.Where(d => member.MatchesIdentity(d.DirectorIdentity)))
            {
                count += reports.Count(r => r.DirectiveId == d.Id && r.Status == ReportStatus.Submitted);
            }
        }
        return count;
    }
}
