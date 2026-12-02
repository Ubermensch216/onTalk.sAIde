using System.IO;
using System.Windows;
using OnTalk.Sidecar.Automation;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.App.Channels;

public sealed record ChannelSendResult(bool Succeeded, bool SentOverOnTalk, string Message);

/// <summary>
/// 스페셜 채널 송수신 오케스트레이터.
/// - 송신: SC1 패킷 인코딩 → 사용자 확인 팝업 → GroupNoteDispatcher로 온톡 쪽지 발송 → 로컬 DB 상태 확정.
/// - 수신: NoteWatcher가 읽은 받은 쪽지에서 SC1 패킷 자동 복호화·권한검증·DB 반영.
/// </summary>
public sealed class SpecialChannelCoordinator
{
    private readonly ProfileStore _store;
    private readonly AppSettings _settings;
    private readonly IPersonalizedAutomation _automation;
    private readonly Func<IReadOnlyList<ContactPerson>> _liveOrgProvider;

    public event Action<ChannelIngestResult?>? DataChanged;

    public SpecialChannelCoordinator(
        ProfileStore store,
        AppSettings settings,
        Func<IReadOnlyList<ContactPerson>> liveOrgProvider,
        IPersonalizedAutomation? automation = null)
    {
        _store = store;
        _settings = settings;
        _liveOrgProvider = liveOrgProvider;
        _automation = automation ?? OnTalkPersonalizedAutomation.Instance;
    }

    public ProfileStore Store => _store;
    public AppSettings Settings => _settings;
    public string LoginId => _store.LoginId;

    public bool CanCreateChannel =>
        ChannelPermissions.CanCreateChannel(_settings.CreationPolicy, _store.LoginId, _settings.ChannelAdminIds);

    public ChannelUserProfile GetCurrentUserProfile() => _store.GetChannelUserProfile();

    public void SaveCurrentUserProfile(string name, string title, IReadOnlyList<string> organization)
    {
        _store.SaveChannelUserProfile(name, title, organization, DateTimeOffset.Now);
        DataChanged?.Invoke(null);
    }

    /// <summary>현재 온톡 조직도 화면의 직원 + 이전에 관찰해 캐시한 직원 목록을 중복 제거해 반환한다.</summary>
    public List<ContactPerson> GetOrgCandidates()
    {
        var merged = new Dictionary<string, ContactPerson>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _liveOrgProvider())
        {
            merged[p.DisplayIdentity] = p;
        }
        foreach (var p in _store.GetOrgCache())
        {
            merged.TryAdd(p.DisplayIdentity, p);
        }
        return merged.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Title, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ContactPerson> GetLiveOrgPeople() => _liveOrgProvider();

    public int GetActionBadgeCount() => _store.CountChannelActionItems(GetCurrentUserProfile());

    public ChannelIngestResult IngestReceivedNote(ReceivedNote note, long? noteId)
    {
        var passphrase = string.IsNullOrWhiteSpace(_settings.ChannelOrgPassphrase) ? null : _settings.ChannelOrgPassphrase;
        var result = _store.IngestChannelPacket(
            note.Body,
            note.SenderName,
            noteId,
            DateTimeOffset.Now,
            passphrase);

        if (result.Status == ChannelIngestStatus.Applied)
        {
            // CH_SYNC나 DIR_UPSERT가 뒤늦게 도착했을 때 앞서 역순으로 열어 실패했던 패킷을 즉시 연쇄 복구한다.
            if (result.PacketType is ChannelPacketType.ChannelSync or ChannelPacketType.DirectiveUpsert)
            {
                _store.RescanStoredNotesForChannels(DateTimeOffset.Now, passphrase);
            }
            DataChanged?.Invoke(result);
        }
        return result;
    }

    public ChannelRescanSummary RescanStoredNotes()
    {
        var passphrase = string.IsNullOrWhiteSpace(_settings.ChannelOrgPassphrase) ? null : _settings.ChannelOrgPassphrase;
        var summary = _store.RescanStoredNotesForChannels(DateTimeOffset.Now, passphrase);
        if (summary.AppliedCount > 0)
        {
            DataChanged?.Invoke(null);
        }
        return summary;
    }

    /// <summary>온톡 쪽지에서 복사한 암호화 텍스트([SC1:...])를 직접 붙여넣어 복호화·반영한다.</summary>
    public ChannelIngestResult IngestManualPacket(string rawText)
    {
        var passphrase = string.IsNullOrWhiteSpace(_settings.ChannelOrgPassphrase) ? null : _settings.ChannelOrgPassphrase;
        var result = _store.IngestChannelPacket(rawText, observedSenderName: null, sourceNoteId: null, DateTimeOffset.Now, passphrase);
        if (result.Status == ChannelIngestStatus.Applied)
        {
            if (result.PacketType is ChannelPacketType.ChannelSync or ChannelPacketType.DirectiveUpsert)
            {
                _store.RescanStoredNotesForChannels(DateTimeOffset.Now, passphrase);
            }
            DataChanged?.Invoke(result);
        }
        return result;
    }

    /// <summary>채널 생성/수정/삭제 후 참여자들에게 CH_SYNC 암호화 패킷을 발송한다.</summary>
    public async Task<ChannelSendResult> SaveAndSyncChannelAsync(
        Window owner,
        SpecialChannel channel,
        IReadOnlyCollection<string>? onlyIdentities = null,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var memberErr = ChannelPermissions.ValidateMembers(channel.Members);
        if (memberErr is not null)
            return new(false, false, memberErr);

        var me = GetCurrentUserProfile();
        var now = DateTimeOffset.Now;
        var packet = ChannelProtocol.BuildChannelSync(
            channel, me, now,
            string.IsNullOrWhiteSpace(_settings.ChannelOrgPassphrase) ? null : _settings.ChannelOrgPassphrase);

        if (!packet.FitsNoteLimit)
            return new(false, false, $"채널 동기화 패킷이 온톡 쪽지 한도({NoteBytes.Limit}B)를 초과했습니다 ({packet.ByteCount:N0}B). 참여자 수나 설명을 줄여 주세요.");

        var recipients = ChannelProtocol.RecipientsForChannelSync(channel, me, onlyIdentities);
        if (recipients.Count == 0)
        {
            _store.SaveChannel(channel);
            DataChanged?.Invoke(null);
            return new(true, false, "채널을 로컬에 저장했습니다. 발송할 다른 참여자가 없어 쪽지 전송은 건너뛰었습니다.");
        }

        var confirm = ConfirmSend(owner, "채널 설정 배포(CH_SYNC)", channel.Name, recipients, packet.ByteCount, [],
            $"채널 ‘{channel.Name}’ 설정(v{channel.Revision}, 참여자 {channel.ActiveMembers.Count}명)을 암호화해 배포합니다.");
        if (!confirm)
        {
            // 새로 연 채널은 발송을 취소해도 로컬에는 남겨 목록에서 사라지지 않게 한다(관리자 화면에서 다시 배포 가능).
            if (_store.GetChannel(channel.Id) is null)
            {
                _store.SaveChannel(channel);
                DataChanged?.Invoke(null);
                return new(false, false, $"채널 ‘{channel.Name}’을(를) 로컬에 저장했습니다. 참여자 배포 쪽지는 보내지 않았습니다.");
            }
            return new(false, false, "사용자가 발송을 취소했습니다.");
        }

        _store.SaveChannel(channel);
        var outcome = await GroupNoteDispatcher.RunAsync(
            recipients, packet.NoteBody, reservation: null, send: true,
            _store, _automation, onProgress, ct, fallbackMatch: ChannelProtocol.LooseRecipientMatch);

        if (outcome.Result == GroupNoteResult.Sent)
        {
            _store.RecordPacketSent(packet.MessageId, channel.Id, ChannelPacketType.ChannelSync, DateTimeOffset.Now);
            DataChanged?.Invoke(null);
            return new(true, true, $"채널 ‘{channel.Name}’ 설정을 {recipients.Count}명에게 암호화 쪽지로 배포했습니다.");
        }

        DataChanged?.Invoke(null);
        return new(false, false, $"채널은 로컬에 저장되었으나 온톡 발송이 완료되지 않았습니다: {outcome.Message}");
    }

    /// <summary>지시 발행/수정/마감 후 대상 보고자 + 채널 관리자에게 DIR_UPSERT 암호화 패킷을 발송한다.</summary>
    public async Task<ChannelSendResult> SaveAndSendDirectiveAsync(
        Window owner,
        SpecialChannel channel,
        ChannelDirective directive,
        IReadOnlyList<string> attachmentPaths,
        IReadOnlyCollection<string>? onlyIdentities = null,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (attachmentPaths.Count > 0 && NoteAttachments.Validate(attachmentPaths) is { } attachErr)
            return new(false, false, attachErr);

        var metas = BuildAttachmentMetas(attachmentPaths, directive.Attachments);
        var pending = directive with { Attachments = metas, SyncState = SyncState.PendingSend };
        var me = GetCurrentUserProfile();
        var now = DateTimeOffset.Now;
        var packet = ChannelProtocol.BuildDirectiveUpsert(channel, pending, me, now);

        if (!packet.FitsNoteLimit)
            return new(false, false, $"지시 패킷이 온톡 쪽지 한도({NoteBytes.Limit}B)를 초과했습니다 ({packet.ByteCount:N0}B). 내용을 조금 줄여 주세요.");

        var recipients = ChannelProtocol.RecipientsForDirective(channel, pending, me, onlyIdentities);
        if (recipients.Count == 0)
        {
            var localOnly = pending with { SyncState = SyncState.Sent };
            _store.SaveDirective(localOnly);
            StoreSenderAttachments("Directive", localOnly.Id, attachmentPaths);
            DataChanged?.Invoke(null);
            return new(true, false, "지시를 저장했습니다. 발송할 다른 수신자가 없어 쪽지 전송은 건너뛰었습니다.");
        }

        var confirm = ConfirmSend(owner, "지시 발행(DIR_UPSERT)", channel.Name, recipients, packet.ByteCount, attachmentPaths,
            $"제목: {directive.Title}\n상태: {directive.Status.ToKorean()} · 기한: {(directive.DueAt is { } d ? d.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "없음")}");
        if (!confirm)
            return new(false, false, "사용자가 지시 발송을 취소했습니다.");

        _store.SaveDirective(pending);
        StoreSenderAttachments("Directive", pending.Id, attachmentPaths);

        var outcome = await GroupNoteDispatcher.RunAsync(
            recipients, packet.NoteBody, reservation: null, send: true,
            _store, _automation, onProgress, ct, attachmentPaths, fallbackMatch: ChannelProtocol.LooseRecipientMatch);

        if (outcome.Result == GroupNoteResult.Sent)
        {
            _store.UpdateDirectiveSyncState(pending.Id, SyncState.Sent, DateTimeOffset.Now);
            _store.RecordPacketSent(packet.MessageId, channel.Id, ChannelPacketType.DirectiveUpsert, DateTimeOffset.Now);
            DataChanged?.Invoke(null);
            return new(true, true, $"지시 ‘{directive.Title}’을(를) {recipients.Count}명(보고자+관리자)에게 발송했습니다.");
        }

        DataChanged?.Invoke(null);
        return new(false, false, $"지시는 '발송 대기'로 임시 저장되었으나 온톡 발송에 실패했습니다: {outcome.Message}");
    }

    /// <summary>보고자의 처리상태·결과 텍스트·첨부파일을 지시자 + 채널 관리자에게 RPT_SUBMIT 패킷으로 발송한다.</summary>
    public async Task<ChannelSendResult> SaveAndSendReportAsync(
        Window owner,
        SpecialChannel channel,
        ChannelDirective directive,
        ChannelReport report,
        IReadOnlyList<string> attachmentPaths,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (attachmentPaths.Count > 0 && NoteAttachments.Validate(attachmentPaths) is { } attachErr)
            return new(false, false, attachErr);

        var metas = BuildAttachmentMetas(attachmentPaths, report.Attachments);
        var pending = report with { Attachments = metas, SyncState = SyncState.PendingSend };
        var me = GetCurrentUserProfile();
        var now = DateTimeOffset.Now;
        var packet = ChannelProtocol.BuildReportSubmit(channel, pending, me, now);

        if (!packet.FitsNoteLimit)
            return new(false, false, $"보고 패킷이 온톡 쪽지 한도({NoteBytes.Limit}B)를 초과했습니다 ({packet.ByteCount:N0}B). 텍스트 길이를 줄여 주세요.");

        var recipients = ChannelProtocol.RecipientsForReportSubmit(channel, directive, me);
        if (recipients.Count == 0)
        {
            var localOnly = pending with { SyncState = SyncState.Sent };
            _store.SaveReport(localOnly);
            StoreSenderAttachments("Report", localOnly.Id, attachmentPaths);
            DataChanged?.Invoke(null);
            return new(true, false, "처리 결과를 저장했습니다. 발송할 다른 수신자가 없어 쪽지 전송은 건너뛰었습니다.");
        }

        var confirm = ConfirmSend(owner, "처리 결과 보고(RPT_SUBMIT)", channel.Name, recipients, packet.ByteCount, attachmentPaths,
            $"지시: {directive.Title}\n처리상태: {report.Status.ToKorean()}");
        if (!confirm)
            return new(false, false, "사용자가 보고 발송을 취소했습니다.");

        _store.SaveReport(pending);
        StoreSenderAttachments("Report", pending.Id, attachmentPaths);

        var outcome = await GroupNoteDispatcher.RunAsync(
            recipients, packet.NoteBody, reservation: null, send: true,
            _store, _automation, onProgress, ct, attachmentPaths, fallbackMatch: ChannelProtocol.LooseRecipientMatch);

        if (outcome.Result == GroupNoteResult.Sent)
        {
            _store.UpdateReportSyncState(pending.Id, SyncState.Sent, DateTimeOffset.Now);
            _store.RecordPacketSent(packet.MessageId, channel.Id, ChannelPacketType.ReportSubmit, DateTimeOffset.Now);
            DataChanged?.Invoke(null);
            return new(true, true, $"처리 결과({report.Status.ToKorean()})를 {recipients.Count}명(지시자+관리자)에게 보고했습니다.");
        }

        DataChanged?.Invoke(null);
        return new(false, false, $"보고 내용은 '발송 대기'로 저장되었으나 온톡 발송에 실패했습니다: {outcome.Message}");
    }

    /// <summary>지시자/관리자의 확인완료 또는 보완요청 검토 결과를 보고자 + 관리자에게 RPT_REVIEW 패킷으로 발송한다.</summary>
    public async Task<ChannelSendResult> SaveAndSendReviewAsync(
        Window owner,
        SpecialChannel channel,
        ChannelDirective directive,
        ChannelReport report,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var pending = report with { SyncState = SyncState.PendingSend };
        var me = GetCurrentUserProfile();
        var now = DateTimeOffset.Now;
        var packet = ChannelProtocol.BuildReportReview(channel, pending, me, now);

        if (!packet.FitsNoteLimit)
            return new(false, false, $"검토 패킷이 온톡 쪽지 한도({NoteBytes.Limit}B)를 초과했습니다 ({packet.ByteCount:N0}B).");

        var recipients = ChannelProtocol.RecipientsForReportReview(channel, report.ReporterIdentity, me);
        if (recipients.Count == 0)
        {
            _store.SaveReport(pending with { SyncState = SyncState.Sent });
            DataChanged?.Invoke(null);
            return new(true, false, "검토 결과를 로컬에 반영했습니다.");
        }

        var confirm = ConfirmSend(owner, $"보고 검토({report.Status.ToKorean()})", channel.Name, recipients, packet.ByteCount, [],
            $"지시: {directive.Title}\n보고자: {report.ReporterName}\n의견: {(string.IsNullOrWhiteSpace(report.ReviewComment) ? "(없음)" : report.ReviewComment)}");
        if (!confirm)
            return new(false, false, "사용자가 검토 발송을 취소했습니다.");

        _store.SaveReport(pending);
        var outcome = await GroupNoteDispatcher.RunAsync(
            recipients, packet.NoteBody, reservation: null, send: true,
            _store, _automation, onProgress, ct, fallbackMatch: ChannelProtocol.LooseRecipientMatch);

        if (outcome.Result == GroupNoteResult.Sent)
        {
            _store.UpdateReportSyncState(pending.Id, SyncState.Sent, DateTimeOffset.Now);
            _store.RecordPacketSent(packet.MessageId, channel.Id, ChannelPacketType.ReportReview, DateTimeOffset.Now);
            DataChanged?.Invoke(null);
            return new(true, true, $"{report.ReporterName}님의 보고를 '{report.Status.ToKorean()}' 처리하여 발송했습니다.");
        }

        DataChanged?.Invoke(null);
        return new(false, false, $"검토 결과는 로컬에 저장되었으나 온톡 발송에 실패했습니다: {outcome.Message}");
    }

    private static bool ConfirmSend(
        Window owner,
        string actionTitle,
        string channelName,
        IReadOnlyList<ContactPerson> recipients,
        int byteCount,
        IReadOnlyList<string> attachments,
        string detail)
    {
        var names = string.Join(", ", recipients.Take(8).Select(r => $"{r.Name}({r.Title})"));
        if (recipients.Count > 8) names += $" 외 {recipients.Count - 8}명";
        var attachText = attachments.Count == 0
            ? "없음"
            : $"{attachments.Count}개 ({string.Join(", ", attachments.Select(Path.GetFileName))})";

        var message =
            $"[{channelName}] {actionTitle}\n\n" +
            $"• 수신자 ({recipients.Count}명): {names}\n" +
            $"• 암호화 패킷 크기: {byteCount:N0} / {NoteBytes.Limit:N0} Bytes\n" +
            $"• 첨부파일: {attachText}\n" +
            $"• 요약:\n{detail}\n\n" +
            "온톡 쪽지 창을 열어 암호화된 스페셜 채널 데이터로 자동 발송하시겠습니까?";

        return Dialogs.Show(owner, message, "스페셜 채널 발송 확인",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;
    }

    private static List<ChannelAttachmentMeta> BuildAttachmentMetas(
        IReadOnlyList<string> newFilePaths,
        IReadOnlyList<ChannelAttachmentMeta> existing)
    {
        var map = new Dictionary<string, ChannelAttachmentMeta>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in existing) map[e.FileName] = e;
        foreach (var path in newFilePaths)
        {
            var meta = ChannelAttachmentMeta.FromFile(path);
            map[meta.FileName] = meta;
        }
        return map.Values.ToList();
    }

    private void StoreSenderAttachments(string ownerType, string ownerId, IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;
        var records = _store.GetChannelAttachments(ownerType, ownerId);
        foreach (var path in filePaths)
        {
            var name = Path.GetFileName(path);
            var rec = records.FirstOrDefault(r => string.Equals(r.FileName, name, StringComparison.OrdinalIgnoreCase));
            if (rec is null || rec.Stored) continue;
            try
            {
                _store.StoreChannelAttachment(rec.Id, File.ReadAllBytes(path), verifyExpectedHash: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
                // 발송 자체를 막지 않고 메타데이터만 유지한다.
            }
        }
    }
}
