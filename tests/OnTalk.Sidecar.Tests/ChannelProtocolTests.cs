using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.Tests;

public sealed class ChannelProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ontalk-saide-ch-tests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 14, 0, 0, KoreanNoteTime.SeoulOffset);

    private static ChannelUserProfile Profile(string login, string name, string title, string dept) =>
        new(login, name, title, [dept]);

    [Fact]
    public void 채널개설_정책_AdminOnly와_AllUsers가_정확히_동작한다()
    {
        Assert.True(ChannelPermissions.CanCreateChannel(ChannelCreationPolicy.AdminOnly, "admin1", ["admin1", "admin2"]));
        Assert.False(ChannelPermissions.CanCreateChannel(ChannelCreationPolicy.AdminOnly, "user1", ["admin1"]));
        Assert.True(ChannelPermissions.CanCreateChannel(ChannelCreationPolicy.AllUsers, "user1", []));
    }

    [Fact]
    public void 개설자_자동관리자_외_별도관리자는_최대_3명까지만_허용된다()
    {
        var cid = Guid.NewGuid().ToString("N");
        var creator = Profile("c1", "김개설", "팀장", "정보화팀").ToMember(cid, ChannelRole.Admin, isCreator: true);
        var a1 = Profile("a1", "박관리1", "주무관", "정보화팀").ToMember(cid, ChannelRole.Admin, isCreator: false);
        var a2 = Profile("a2", "박관리2", "주무관", "정보화팀").ToMember(cid, ChannelRole.Admin, isCreator: false);
        var a3 = Profile("a3", "박관리3", "주무관", "정보화팀").ToMember(cid, ChannelRole.Admin, isCreator: false);
        var a4 = Profile("a4", "박관리4", "주무관", "정보화팀").ToMember(cid, ChannelRole.Admin, isCreator: false);

        Assert.Null(ChannelPermissions.ValidateMembers([creator, a1, a2, a3]));
        var err = ChannelPermissions.ValidateMembers([creator, a1, a2, a3, a4]);
        Assert.NotNull(err);
        Assert.Contains("3명", err);

        // 개설자 외 추가 관리자는 별도 관리자 목록을 변경할 수 없다
        var nonCreatorAuthErr = ChannelPermissions.ValidateMemberChangeAuthorization(a1, [creator, a1], [creator, a1, a2]);
        Assert.NotNull(nonCreatorAuthErr);
        Assert.Contains("개설자", nonCreatorAuthErr);

        // 개설자는 별도 관리자 추가 가능
        Assert.Null(ChannelPermissions.ValidateMemberChangeAuthorization(creator, [creator, a1], [creator, a1, a2]));
    }

    [Fact]
    public void 온톡_쪽지_패킷으로_관리자_지시자_보고자_전체_협업과_집계가_동기화된다()
    {
        var adminUser = Profile("admin01", "홍관리", "과장", "총무과");
        var directorUser = Profile("dir01", "이지시", "팀장", "보안팀");
        var reporter1 = Profile("rep01", "박보고", "주무관", "운영1팀");
        var reporter2 = Profile("rep02", "최보고", "주무관", "운영2팀");

        using var adminStore = ProfileStore.Open(_root, adminUser.LoginId);
        using var dirStore = ProfileStore.Open(_root, directorUser.LoginId);
        using var rep1Store = ProfileStore.Open(_root, reporter1.LoginId);

        // 1. 관리자가 채널 생성 및 CH_SYNC 패킷 발행
        var cid = Guid.NewGuid().ToString("N");
        var channel = new SpecialChannel(
            cid, "보안점검 채널", "월간 보안점검 지시/보고", ChannelStatus.Active, 1, 1,
            ChannelCrypto.GenerateChannelKey(),
            adminUser.LoginId, adminUser.DisplayIdentity, adminUser.Name, Now, Now,
            [
                adminUser.ToMember(cid, ChannelRole.Admin, isCreator: true),
                directorUser.ToMember(cid, ChannelRole.Director, isCreator: false),
                reporter1.ToMember(cid, ChannelRole.Reporter, isCreator: false),
                reporter2.ToMember(cid, ChannelRole.Reporter, isCreator: false),
            ]);
        adminStore.SaveChannel(channel);

        var syncRecipients = ChannelProtocol.RecipientsForChannelSync(channel, adminUser);
        Assert.Equal(3, syncRecipients.Count); // 본인 제외 3명

        var syncPacket = ChannelProtocol.BuildChannelSync(channel, adminUser, Now);
        Assert.True(syncPacket.FitsNoteLimit);

        // 지시자·보고자가 온톡 쪽지를 열어 CH_SYNC 자동 디코딩
        var dirSync = dirStore.IngestChannelPacket(syncPacket.NoteBody, adminUser.Name, null, Now.AddMinutes(1));
        var repSync = rep1Store.IngestChannelPacket(syncPacket.NoteBody, adminUser.Name, null, Now.AddMinutes(1));
        Assert.Equal(ChannelIngestStatus.Applied, dirSync.Status);
        Assert.Equal(ChannelIngestStatus.Applied, repSync.Status);
        Assert.Equal("보안점검 채널", rep1Store.GetChannel(cid)!.Name);

        // 동일 패킷 재열람 시 멱등성 보장(중복 무시)
        var dupSync = rep1Store.IngestChannelPacket(syncPacket.NoteBody, adminUser.Name, null, Now.AddMinutes(2));
        Assert.Equal(ChannelIngestStatus.DuplicateIgnored, dupSync.Status);

        // 2. 지시자가 지시 발행 (수신자: 보고자2명 + 관리자1명 = 3명)
        var dirChannel = dirStore.GetChannel(cid)!;
        var directive = new ChannelDirective(
            Guid.NewGuid().ToString("N"), cid, directorUser.DisplayIdentity, directorUser.LoginId, directorUser.Name,
            "12월 PC 패치 점검", "전 직원 백신 및 OS 패치 여부 확인 후 보고", DirectivePriority.Urgent,
            Now.AddDays(2), DirectiveStatus.Open, SyncState.Sent, 1, [], [], Now.AddMinutes(5), Now.AddMinutes(5));
        dirStore.SaveDirective(directive);

        var dirRecipients = ChannelProtocol.RecipientsForDirective(dirChannel, directive, directorUser);
        Assert.Equal(3, dirRecipients.Count);
        Assert.Contains(dirRecipients, r => r.Name == "홍관리");
        Assert.Contains(dirRecipients, r => r.Name == "박보고");
        Assert.Contains(dirRecipients, r => r.Name == "최보고");

        var dirPacket = ChannelProtocol.BuildDirectiveUpsert(dirChannel, directive, directorUser, Now.AddMinutes(5));
        Assert.Equal(ChannelIngestStatus.Applied, rep1Store.IngestChannelPacket(dirPacket.NoteBody, directorUser.Name, null, Now.AddMinutes(6)).Status);
        Assert.Equal(ChannelIngestStatus.Applied, adminStore.IngestChannelPacket(dirPacket.NoteBody, directorUser.Name, null, Now.AddMinutes(6)).Status);

        // 3. 보고자1이 처리 결과 제출 (수신자: 지시자 + 관리자)
        var repChannel = rep1Store.GetChannel(cid)!;
        var repDirective = rep1Store.GetDirective(directive.Id)!;
        var report = new ChannelReport(
            ChannelReport.BuildId(directive.Id, reporter1.DisplayIdentity), directive.Id, cid,
            reporter1.DisplayIdentity, reporter1.LoginId, reporter1.Name, reporter1.Title, reporter1.OrgLabel,
            ReportStatus.Submitted, "운영1팀 PC 15대 패치 완료", "", SyncState.Sent, 1,
            [new ChannelAttachmentMeta("점검표.xlsx", 1024, "ABC123")],
            Now.AddMinutes(7), Now.AddMinutes(10), null, Now.AddMinutes(10));
        rep1Store.SaveReport(report);

        var repRecipients = ChannelProtocol.RecipientsForReportSubmit(repChannel, repDirective, reporter1);
        Assert.Equal(2, repRecipients.Count);
        Assert.Contains(repRecipients, r => r.Name == "이지시");
        Assert.Contains(repRecipients, r => r.Name == "홍관리");

        var repPacket = ChannelProtocol.BuildReportSubmit(repChannel, report, reporter1, Now.AddMinutes(10));
        Assert.Equal(ChannelIngestStatus.Applied, dirStore.IngestChannelPacket(repPacket.NoteBody, reporter1.Name, null, Now.AddMinutes(11)).Status);
        Assert.Equal(ChannelIngestStatus.Applied, adminStore.IngestChannelPacket(repPacket.NoteBody, reporter1.Name, null, Now.AddMinutes(11)).Status);

        // 4. 지시자가 확인완료(Approved) 검토 전송
        var approved = dirStore.GetReport(report.Id)! with
        {
            Status = ReportStatus.Approved,
            ReviewComment = "확인 완료했습니다.",
            Revision = 2,
            ReviewedAt = Now.AddMinutes(15),
            UpdatedAt = Now.AddMinutes(15),
        };
        dirStore.SaveReport(approved);
        var reviewPacket = ChannelProtocol.BuildReportReview(dirChannel, approved, directorUser, Now.AddMinutes(15));
        Assert.Equal(ChannelIngestStatus.Applied, rep1Store.IngestChannelPacket(reviewPacket.NoteBody, directorUser.Name, null, Now.AddMinutes(16)).Status);
        Assert.Equal(ChannelIngestStatus.Applied, adminStore.IngestChannelPacket(reviewPacket.NoteBody, directorUser.Name, null, Now.AddMinutes(16)).Status);

        Assert.Equal(ReportStatus.Approved, rep1Store.GetReport(report.Id)!.Status);

        // 5. 관리자 집계 및 CSV/XLSX 내보내기 검증
        var agg = ChannelAggregation.Compute(adminStore.GetChannel(cid)!, adminStore.GetDirectives(cid), adminStore.GetReports(cid), Now.AddDays(3));
        Assert.Equal(1, agg.Kpi.TotalDirectives);
        Assert.Equal(2, agg.Kpi.TotalReportSlots); // 보고자 2명
        Assert.Equal(1, agg.Kpi.ApprovedCount);    // 박보고 완료
        Assert.Equal(1, agg.Kpi.UnreadCount);      // 최보고 미확인
        Assert.Equal(1, agg.Kpi.OverdueCount);     // 기한(2일) 경과로 최보고 지연 1건
        Assert.Equal(50.0, agg.Kpi.CompletionRate);

        var xlsxPath = Path.Combine(_root, "agg.xlsx");
        ChannelAggregation.WriteXlsxFile(xlsxPath, adminStore.GetChannel(cid)!, adminStore.GetDirectives(cid), adminStore.GetReports(cid), Now.AddDays(3));
        Assert.True(File.Exists(xlsxPath));
        Assert.True(new FileInfo(xlsxPath).Length > 0);
    }

    [Fact]
    public void 발신자_사칭이나_권한없는_패킷은_거부된다()
    {
        var admin = Profile("admin01", "홍관리", "과장", "총무과");
        var reporter = Profile("rep01", "박보고", "주무관", "운영팀");
        using var store = ProfileStore.Open(_root, admin.LoginId);

        var cid = Guid.NewGuid().ToString("N");
        var channel = new SpecialChannel(
            cid, "보안채널", "", ChannelStatus.Active, 1, 1, ChannelCrypto.GenerateChannelKey(),
            admin.LoginId, admin.DisplayIdentity, admin.Name, Now, Now,
            [
                admin.ToMember(cid, ChannelRole.Admin, isCreator: true),
                reporter.ToMember(cid, ChannelRole.Reporter, isCreator: false),
            ]);
        store.SaveChannel(channel);

        // 보고자가 지시 패킷을 보내면 권한 부족으로 거부
        var fakeDir = new ChannelDirective(
            Guid.NewGuid().ToString("N"), cid, reporter.DisplayIdentity, reporter.LoginId, reporter.Name,
            "무단 지시", "내용", DirectivePriority.Normal, null, DirectiveStatus.Open, SyncState.Sent, 1, [], [], Now, Now);
        var pkt = ChannelProtocol.BuildDirectiveUpsert(channel, fakeDir, reporter, Now);

        var rejectedRole = store.IngestChannelPacket(pkt.NoteBody, reporter.Name, null, Now);
        Assert.Equal(ChannelIngestStatus.Rejected, rejectedRole.Status);

        // 온톡 발신자 이름과 패킷 발신자 이름이 다르면 사칭으로 거부
        var spoofed = ChannelProtocol.BuildChannelSync(channel with { Revision = 2 }, admin, Now);
        var rejectedSpoof = store.IngestChannelPacket(spoofed.NoteBody, "다른사람", null, Now);
        Assert.Equal(ChannelIngestStatus.Rejected, rejectedSpoof.Status);
    }

    [Fact]
    public void 지시_쪽지를_채널초대보다_먼저_열었어도_보관쪽지_재스캔으로_자동_복구된다()
    {
        var admin = Profile("admin01", "홍관리", "과장", "총무과");
        var reporterOrg = new ContactPerson("k1", "임보고", "지방행정주사/주무관", ["OO구청", "교통국", "주차관리과"]);
        var cid = Guid.NewGuid().ToString("N");
        var ch = new SpecialChannel(
            cid, "주차점검 채널", "설명", ChannelStatus.Active, 1, 1, ChannelCrypto.GenerateChannelKey(),
            admin.LoginId, admin.DisplayIdentity, admin.Name, Now, Now,
            [
                admin.ToMember(cid, ChannelRole.Admin | ChannelRole.Director, isCreator: true),
                ChannelMember.FromContactPerson(cid, reporterOrg, ChannelRole.Reporter),
            ]);

        var directive = new ChannelDirective(
            Guid.NewGuid().ToString("N"), cid, admin.DisplayIdentity, admin.LoginId, admin.Name,
            "현장 점검 지시", "오늘 오후까지 보고 바랍니다.", DirectivePriority.Urgent,
            Now.AddDays(1), DirectiveStatus.Open, SyncState.Sent, 1, [], [], Now.AddMinutes(5), Now.AddMinutes(5));

        var syncPkt = ChannelProtocol.BuildChannelSync(ch, admin, Now);
        var dirPkt = ChannelProtocol.BuildDirectiveUpsert(ch, directive, admin, Now.AddMinutes(5));

        // 보고자가 지시 쪽지를 먼저 열고, 나중에 초대 쪽지를 열어 note 테이블에 역순으로 저장된 상황
        using var repStore = ProfileStore.Open(_root, "rep_oob");
        repStore.SaveReceived(new ReceivedNote(admin.Name, "과장 | 총무과", "오후 3:05", new NoteTime(Now.AddMinutes(5), true), 2, dirPkt.NoteBody, []), Now.AddMinutes(6));
        repStore.SaveReceived(new ReceivedNote(admin.Name, "과장 | 총무과", "오후 3:00", new NoteTime(Now, true), 2, syncPkt.NoteBody, []), Now.AddMinutes(7));

        var summary = repStore.RescanStoredNotesForChannels(Now.AddMinutes(8));
        Assert.Equal(2, summary.FoundNotes);
        Assert.Equal(2, summary.AppliedCount);
        Assert.Equal(0, summary.RejectedCount);

        var loadedChannel = repStore.GetChannel(cid);
        Assert.NotNull(loadedChannel);
        Assert.Single(repStore.GetDirectives(cid));

        // 보고자가 프로필을 축약 입력('주무관', '주차관리과')해도 조직도 전체 경로와 자동 매칭된다
        var shortProfile = new ChannelUserProfile("rep_oob", "임보고", "주무관", ["주차관리과"]);
        var matched = loadedChannel!.FindMember(shortProfile);
        Assert.NotNull(matched);
        Assert.True(ChannelPermissions.IsReporter(matched));
    }

    [Fact]
    public void 프로필을_축약입력한_보고자의_보고도_지시자에게_반영된다()
    {
        var admin = Profile("admin01", "홍관리", "과장", "총무과");
        var directorOrg = new ContactPerson("d1", "이지시", "지방행정사무관/팀장", ["OO구청", "교통국", "주차관리과"]);
        var reporterOrg = new ContactPerson("r1", "임보고", "지방행정주사/주무관", ["OO구청", "교통국", "주차관리과"]);
        var cid = Guid.NewGuid().ToString("N");
        var ch = new SpecialChannel(
            cid, "주차점검 채널", "", ChannelStatus.Active, 1, 1, ChannelCrypto.GenerateChannelKey(),
            admin.LoginId, admin.DisplayIdentity, admin.Name, Now, Now,
            [
                admin.ToMember(cid, ChannelRole.Admin, isCreator: true),
                ChannelMember.FromContactPerson(cid, directorOrg, ChannelRole.Director),
                ChannelMember.FromContactPerson(cid, reporterOrg, ChannelRole.Reporter),
            ]);
        using var dirStore = ProfileStore.Open(_root, "dir_short");
        dirStore.SaveChannel(ch);
        var directive = new ChannelDirective(
            Guid.NewGuid().ToString("N"), cid, ChannelMember.FromContactPerson(cid, directorOrg, ChannelRole.Director).DisplayIdentity,
            "dir_short", "이지시", "점검 지시", "보고 바랍니다.", DirectivePriority.Normal, null,
            DirectiveStatus.Open, SyncState.Sent, 1, [], [], Now, Now);
        dirStore.SaveDirective(directive);

        // 보고자는 프로필을 '주무관' / '주차관리과'로 짧게 입력했다.
        var shortReporter = new ChannelUserProfile("rep_short", "임보고", "주무관", ["주차관리과"]);
        var myMember = ch.FindMember(shortReporter)!;
        var report = new ChannelReport(
            ChannelReport.BuildId(directive.Id, myMember.DisplayIdentity), directive.Id, cid,
            myMember.DisplayIdentity, "rep_short", myMember.Name, myMember.Title, myMember.OrgLabel,
            ReportStatus.Submitted, "완료", "", SyncState.PendingSend, 1, [], Now, Now, null, Now);

        // 패킷 발신자는 프로필이 아니라 채널 명부의 신원으로 실려야 한다.
        var pkt = ChannelProtocol.BuildReportSubmit(ch, report, shortReporter, Now.AddMinutes(1));
        var applied = dirStore.IngestChannelPacket(pkt.NoteBody, "임보고", null, Now.AddMinutes(2));
        Assert.Equal(ChannelIngestStatus.Applied, applied.Status);
        Assert.Equal(ReportStatus.Submitted, dirStore.GetReport(report.Id)!.Status);
    }

    [Fact]
    public void 직접입력한_개설자_정보도_온톡_검색결과와_느슨하게_매칭된다()
    {
        var typedCreator = new ContactPerson("sc:x", "홍관리", "주무관", ["총무과"]);
        var onTalkRow = new Recipient("홍관리", "지방행정주사/주무관", ["OO구청", "행정국", "총무과"]);
        Assert.False(PreparedRecipientMatch.Matches(typedCreator, onTalkRow)); // 기존 엄격 규칙은 실패
        Assert.True(ChannelProtocol.LooseRecipientMatch(typedCreator, onTalkRow));

        Assert.True(ChannelProtocol.LooseRecipientMatch(new ContactPerson("sc:y", "홍관리", "", []), onTalkRow));
        Assert.False(ChannelProtocol.LooseRecipientMatch(typedCreator, onTalkRow with { Name = "홍관리2" }));
        Assert.False(ChannelProtocol.LooseRecipientMatch(typedCreator, onTalkRow with { Details = ["OO구청", "교통국", "주차관리과"] }));
        Assert.False(ChannelProtocol.LooseRecipientMatch(typedCreator, onTalkRow with { Title = "팀장" }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
