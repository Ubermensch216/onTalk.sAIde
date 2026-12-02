using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnTalk.Sidecar.Core.Channels;

/// <summary>쪽지 4,000B 제한 내에서 최대 효율을 내기 위해 축약 필드명을 사용하는 프로토콜 DTO.</summary>
public sealed record PacketSender(
    [property: JsonPropertyName("id")] string Identity,
    [property: JsonPropertyName("l")] string LoginId,
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("t")] string Title,
    [property: JsonPropertyName("o")] IReadOnlyList<string> Organization)
{
    public static PacketSender FromProfile(ChannelUserProfile user) => new(
        user.DisplayIdentity.Length > 0 ? user.DisplayIdentity : $"login:{user.LoginId}",
        user.LoginId,
        user.Name.Length > 0 ? user.Name : user.LoginId,
        user.Title,
        user.Organization);

    /// <summary>
    /// 채널 안에서 보내는 패킷의 발신자. 내 프로필(직접 입력한 짧은 직급·소속일 수 있음) 대신
    /// 채널 참여자 명부에 기록된 신원을 그대로 실어 보내야 받는 쪽이 같은 참여자로 정확히 찾는다.
    /// </summary>
    public static PacketSender ForChannel(SpecialChannel channel, ChannelUserProfile user)
    {
        var member = channel.FindMember(user);
        return member is null
            ? FromProfile(user)
            : new(member.DisplayIdentity, user.LoginId, member.Name.Length > 0 ? member.Name : user.Name,
                member.Title, member.Organization);
    }
}

public sealed record PacketAttachment(
    [property: JsonPropertyName("fn")] string FileName,
    [property: JsonPropertyName("sz")] long Size,
    [property: JsonPropertyName("h")] string Sha256)
{
    public ChannelAttachmentMeta ToMeta() => new(FileName, Size, Sha256);
    public static PacketAttachment FromMeta(ChannelAttachmentMeta m) => new(m.FileName, m.Size, m.Sha256);
}

public sealed record PacketMember(
    [property: JsonPropertyName("id")] string DisplayIdentity,
    [property: JsonPropertyName("l")] string LoginId,
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("t")] string Title,
    [property: JsonPropertyName("o")] IReadOnlyList<string> Organization,
    [property: JsonPropertyName("r")] int Roles,
    [property: JsonPropertyName("c")] bool IsCreator,
    [property: JsonPropertyName("a")] bool Active)
{
    public ChannelMember ToModel(string channelId) => new(
        channelId, DisplayIdentity, LoginId, Name, Title, Organization, (ChannelRole)Roles, IsCreator, Active);

    public static PacketMember FromModel(ChannelMember m) => new(
        m.DisplayIdentity, m.LoginId, m.Name, m.Title, m.Organization, (int)m.Roles, m.IsCreator, m.Active);
}

public sealed record ChannelSyncPayload(
    [property: JsonPropertyName("mid")] string MessageId,
    [property: JsonPropertyName("cid")] string ChannelId,
    [property: JsonPropertyName("at")] DateTimeOffset SentAt,
    [property: JsonPropertyName("s")] PacketSender Sender,
    [property: JsonPropertyName("nm")] string Name,
    [property: JsonPropertyName("ds")] string Description,
    [property: JsonPropertyName("st")] int Status,
    [property: JsonPropertyName("rv")] int Revision,
    [property: JsonPropertyName("kv")] int KeyVersion,
    [property: JsonPropertyName("k")] string KeyBase64,
    [property: JsonPropertyName("cr")] string CreatorIdentity,
    [property: JsonPropertyName("crl")] string CreatorLoginId,
    [property: JsonPropertyName("crn")] string CreatorName,
    [property: JsonPropertyName("cat")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("mb")] IReadOnlyList<PacketMember> Members);

public sealed record DirectiveUpsertPayload(
    [property: JsonPropertyName("mid")] string MessageId,
    [property: JsonPropertyName("cid")] string ChannelId,
    [property: JsonPropertyName("at")] DateTimeOffset SentAt,
    [property: JsonPropertyName("s")] PacketSender Sender,
    [property: JsonPropertyName("did")] string DirectiveId,
    [property: JsonPropertyName("tt")] string Title,
    [property: JsonPropertyName("ct")] string Content,
    [property: JsonPropertyName("pr")] int Priority,
    [property: JsonPropertyName("du")] DateTimeOffset? DueAt,
    [property: JsonPropertyName("st")] int Status,
    [property: JsonPropertyName("rv")] int Revision,
    [property: JsonPropertyName("tg")] IReadOnlyList<string> TargetReporters,
    [property: JsonPropertyName("af")] IReadOnlyList<PacketAttachment> Attachments,
    [property: JsonPropertyName("cat")] DateTimeOffset CreatedAt);

public sealed record ReportSubmitPayload(
    [property: JsonPropertyName("mid")] string MessageId,
    [property: JsonPropertyName("cid")] string ChannelId,
    [property: JsonPropertyName("at")] DateTimeOffset SentAt,
    [property: JsonPropertyName("s")] PacketSender Sender,
    [property: JsonPropertyName("did")] string DirectiveId,
    [property: JsonPropertyName("st")] int Status,
    [property: JsonPropertyName("tx")] string ResultText,
    [property: JsonPropertyName("rv")] int Revision,
    [property: JsonPropertyName("ra")] DateTimeOffset? ReadAt,
    [property: JsonPropertyName("sa")] DateTimeOffset? SubmittedAt,
    [property: JsonPropertyName("af")] IReadOnlyList<PacketAttachment> Attachments);

public sealed record ReportReviewPayload(
    [property: JsonPropertyName("mid")] string MessageId,
    [property: JsonPropertyName("cid")] string ChannelId,
    [property: JsonPropertyName("at")] DateTimeOffset SentAt,
    [property: JsonPropertyName("s")] PacketSender Sender,
    [property: JsonPropertyName("did")] string DirectiveId,
    [property: JsonPropertyName("rid")] string ReporterIdentity,
    [property: JsonPropertyName("st")] int Status,
    [property: JsonPropertyName("cm")] string Comment,
    [property: JsonPropertyName("rv")] int Revision);

public sealed record EncodedPacket(
    string MessageId,
    ChannelPacketType Type,
    string ChannelId,
    string NoteBody,
    int ByteCount)
{
    public bool FitsNoteLimit => ByteCount <= NoteBytes.Limit;
}

public static class ChannelProtocol
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static EncodedPacket BuildChannelSync(
        SpecialChannel channel,
        ChannelUserProfile sender,
        DateTimeOffset now,
        string? orgPassphrase = null,
        string? messageId = null)
    {
        var mid = messageId ?? Guid.NewGuid().ToString("N");
        var payload = new ChannelSyncPayload(
            mid,
            channel.Id,
            now,
            PacketSender.ForChannel(channel, sender),
            channel.Name,
            channel.Description,
            (int)channel.Status,
            channel.Revision,
            channel.KeyVersion,
            Convert.ToBase64String(channel.Key),
            channel.CreatorIdentity,
            channel.CreatorLoginId,
            channel.CreatorName,
            channel.CreatedAt,
            channel.Members.Select(PacketMember.FromModel).ToList());

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var (body, bytes) = ChannelCrypto.EncodeEnvelope(
            channel.Id, ChannelPacketType.ChannelSync, (ushort)channel.KeyVersion, json, orgPassphrase);
        return new(mid, ChannelPacketType.ChannelSync, channel.Id, body, bytes);
    }

    public static EncodedPacket BuildDirectiveUpsert(
        SpecialChannel channel,
        ChannelDirective directive,
        ChannelUserProfile sender,
        DateTimeOffset now,
        string? messageId = null)
    {
        var mid = messageId ?? Guid.NewGuid().ToString("N");
        var allReporters = channel.ActiveReporters.Select(m => m.DisplayIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = directive.TargetReporterIdentities.Count == 0 ||
                      (allReporters.Count > 0 && allReporters.SetEquals(directive.TargetReporterIdentities))
            ? ["*"]
            : directive.TargetReporterIdentities;

        var payload = new DirectiveUpsertPayload(
            mid,
            channel.Id,
            now,
            PacketSender.ForChannel(channel, sender),
            directive.Id,
            directive.Title,
            directive.Content,
            (int)directive.Priority,
            directive.DueAt,
            (int)directive.Status,
            directive.Revision,
            targets,
            directive.Attachments.Select(PacketAttachment.FromMeta).ToList(),
            directive.CreatedAt);

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var (body, bytes) = ChannelCrypto.EncodeChannel(
            channel.Id, ChannelPacketType.DirectiveUpsert, (ushort)channel.KeyVersion, channel.Key, json);
        return new(mid, ChannelPacketType.DirectiveUpsert, channel.Id, body, bytes);
    }

    public static EncodedPacket BuildReportSubmit(
        SpecialChannel channel,
        ChannelReport report,
        ChannelUserProfile sender,
        DateTimeOffset now,
        string? messageId = null)
    {
        var mid = messageId ?? Guid.NewGuid().ToString("N");
        var payload = new ReportSubmitPayload(
            mid,
            channel.Id,
            now,
            PacketSender.ForChannel(channel, sender),
            report.DirectiveId,
            (int)report.Status,
            report.ResultText,
            report.Revision,
            report.ReadAt,
            report.SubmittedAt,
            report.Attachments.Select(PacketAttachment.FromMeta).ToList());

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var (body, bytes) = ChannelCrypto.EncodeChannel(
            channel.Id, ChannelPacketType.ReportSubmit, (ushort)channel.KeyVersion, channel.Key, json);
        return new(mid, ChannelPacketType.ReportSubmit, channel.Id, body, bytes);
    }

    public static EncodedPacket BuildReportReview(
        SpecialChannel channel,
        ChannelReport report,
        ChannelUserProfile sender,
        DateTimeOffset now,
        string? messageId = null)
    {
        var mid = messageId ?? Guid.NewGuid().ToString("N");
        var payload = new ReportReviewPayload(
            mid,
            channel.Id,
            now,
            PacketSender.ForChannel(channel, sender),
            report.DirectiveId,
            report.ReporterIdentity,
            (int)report.Status,
            report.ReviewComment,
            report.Revision);

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var (body, bytes) = ChannelCrypto.EncodeChannel(
            channel.Id, ChannelPacketType.ReportReview, (ushort)channel.KeyVersion, channel.Key, json);
        return new(mid, ChannelPacketType.ReportReview, channel.Id, body, bytes);
    }

    public static T? DeserializePayload<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);

    /// <summary>온톡 받은 쪽지의 발신자 이름과 패킷 내부 발신자 이름을 교차 검증해 위조를 차단한다.</summary>
    public static bool VerifySenderName(string? observedOnTalkSenderName, PacketSender packetSender)
    {
        if (string.IsNullOrWhiteSpace(observedOnTalkSenderName)) return true;
        var observed = observedOnTalkSenderName.Trim();
        var pktName = packetSender.Name.Trim();
        if (pktName.Length == 0) return true;
        // 발신자가 아직 프로필 이름을 설정하지 않아 LoginId가 들어간 경우는 허용(암호키+권한으로 검증).
        if (!string.IsNullOrWhiteSpace(packetSender.LoginId) &&
            string.Equals(pktName, packetSender.LoginId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.Equals(observed, pktName, StringComparison.Ordinal) ||
               observed.Contains(pktName, StringComparison.Ordinal) ||
               pktName.Contains(observed, StringComparison.Ordinal);
    }

    /// <summary>채널 동기화(CH_SYNC) 수신자: 채널 내 본인 제외 전체 활성 참여자(또는 재전송 대상).</summary>
    public static IReadOnlyList<ContactPerson> RecipientsForChannelSync(
        SpecialChannel channel,
        ChannelUserProfile sender,
        IReadOnlyCollection<string>? onlyIdentities = null)
    {
        return channel.ActiveMembers
            .Where(m => !m.Matches(sender))
            .Where(m => onlyIdentities is null || onlyIdentities.Any(m.MatchesIdentity))
            .GroupBy(m => m.DisplayIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().ToContactPerson())
            .ToList();
    }

    /// <summary>지시 발행(DIR_UPSERT) 수신자: 대상 보고자들 + 모든 채널 관리자 (본인 제외).</summary>
    public static IReadOnlyList<ContactPerson> RecipientsForDirective(
        SpecialChannel channel,
        ChannelDirective directive,
        ChannelUserProfile sender,
        IReadOnlyCollection<string>? onlyIdentities = null)
    {
        var recipients = channel.ActiveMembers
            .Where(m => !m.Matches(sender))
            .Where(m =>
                (m.Roles.HasFlag(ChannelRole.Reporter) && directive.TargetsReporter(m)) ||
                m.Roles.HasFlag(ChannelRole.Admin));

        if (onlyIdentities is not null)
        {
            recipients = recipients.Where(m => onlyIdentities.Any(m.MatchesIdentity));
        }

        return recipients
            .GroupBy(m => m.DisplayIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().ToContactPerson())
            .ToList();
    }

    /// <summary>보고 제출(RPT_SUBMIT) 수신자: 해당 지시의 지시자 + 모든 채널 관리자 (본인 제외).</summary>
    public static IReadOnlyList<ContactPerson> RecipientsForReportSubmit(
        SpecialChannel channel,
        ChannelDirective directive,
        ChannelUserProfile sender)
    {
        return channel.ActiveMembers
            .Where(m => !m.Matches(sender))
            .Where(m =>
                m.MatchesIdentity(directive.DirectorIdentity) ||
                (!string.IsNullOrWhiteSpace(directive.DirectorLoginId) && m.MatchesIdentity(directive.DirectorLoginId)) ||
                m.Roles.HasFlag(ChannelRole.Admin))
            .GroupBy(m => m.DisplayIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().ToContactPerson())
            .ToList();
    }

    /// <summary>
    /// 온톡 '받는 사람 추가' 검색 결과에서 정확 일치(이름·직급·소속 전체)가 없을 때 쓰는 보조 판정.
    /// 개설자처럼 프로필을 직접 입력해 직급이 '주무관', 소속이 '총무과'처럼 짧게 기록된 참여자도 찾도록
    /// 이름은 정확히, 직급은 서로 포함 관계, 소속은 한 단계라도 겹치면 같은 사람으로 본다.
    /// 호출하는 쪽에서 검색 결과 가운데 정확히 한 명일 때만 사용해야 한다.
    /// </summary>
    public static bool LooseRecipientMatch(ContactPerson person, Recipient candidate)
    {
        if (!string.Equals(person.Name.Trim(), candidate.Name.Trim(), StringComparison.Ordinal)) return false;

        var wantTitle = person.Title.Trim();
        var gotTitle = candidate.Title.Trim();
        var titleOk = wantTitle.Length == 0 || gotTitle.Length == 0 ||
                      gotTitle.Contains(wantTitle, StringComparison.OrdinalIgnoreCase) ||
                      wantTitle.Contains(gotTitle, StringComparison.OrdinalIgnoreCase);
        if (!titleOk) return false;

        static string[] Segments(IEnumerable<string> values) => values
            .SelectMany(v => v.Split(['/', '|', '·', '>', ',', ' ', ' '],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
        var want = Segments(person.Organization);
        if (want.Length == 0) return true;
        var got = Segments(candidate.Details);
        if (got.Length == 0) return true;
        return want.Any(w => got.Any(g =>
            g.Contains(w, StringComparison.OrdinalIgnoreCase) || w.Contains(g, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>보고 검토(RPT_REVIEW) 수신자: 해당 보고자 + 모든 채널 관리자 (본인 제외).</summary>
    public static IReadOnlyList<ContactPerson> RecipientsForReportReview(
        SpecialChannel channel,
        string reporterIdentity,
        ChannelUserProfile sender)
    {
        return channel.ActiveMembers
            .Where(m => !m.Matches(sender))
            .Where(m =>
                m.MatchesIdentity(reporterIdentity) ||
                m.Roles.HasFlag(ChannelRole.Admin))
            .GroupBy(m => m.DisplayIdentity, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First().ToContactPerson())
            .ToList();
    }
}
