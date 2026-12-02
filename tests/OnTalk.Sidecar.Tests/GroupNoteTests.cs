using OnTalk.Sidecar.Automation;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.Tests;

public sealed class GroupNoteTests
{
    private static readonly ContactPerson Kim = new("1", "김예시", "주무관", ["예시시", "총무과"]);
    private static readonly ContactPerson Lee = new("2", "이예시", "주무관", ["예시시", "회계과"]);

    [Fact]
    public async Task 같은_쪽지는_한_창에_모두_추가하고_예약까지_검증한_뒤_한번_보낸다()
    {
        var log = new FakeLog();
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>
        {
            ["김예시"] = [Row("김예시", "주무관", "예시시 / 총무과")],
            ["이예시"] = [Row("이예시", "주무관", "예시시 / 회계과")],
        });
        var at = new DateTime(2026, 10, 20, 9, 30, 0);

        var outcome = await GroupNoteDispatcher.RunAsync([Kim, Lee], "회의 안내\r\n내일 10시", at, true, log, fake);

        Assert.Equal(GroupNoteResult.Sent, outcome.Result);
        Assert.True(outcome.Attempted);
        Assert.Equal(1, fake.EnsureCount);
        Assert.Equal(1, fake.SendCount);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(["김예시", "이예시"], entry.Names);
        Assert.Equal("회의 안내\n내일 10시", entry.Body);
        Assert.Equal(at, entry.ReserveAt);
        Assert.Equal(DispatchStatus.WindowClosed, entry.Status);
    }

    [Fact]
    public async Task 한_사람이라도_확정하지_못하면_일부에게_보내지_않고_멈춘다()
    {
        var log = new FakeLog();
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>
        {
            ["김예시"] = [Row("김예시", "주무관", "예시시 / 총무과")],
            ["이예시"] = [Row("이예시", "주무관", "예시시 / 회계과"), Row("이예시", "주무관", "예시시 / 회계과")],
        });

        var outcome = await GroupNoteDispatcher.RunAsync([Kim, Lee], "안내", null, true, log, fake);

        Assert.Equal(GroupNoteResult.Stopped, outcome.Result);
        Assert.False(outcome.Attempted);
        Assert.Equal(1, outcome.AddedCount);
        Assert.Equal(1, fake.ClosedSearchCount);
        Assert.Equal(0, fake.SendCount);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task 준비만_하면_온톡_창을_채우고_전송하지_않는다()
    {
        var log = new FakeLog();
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>
        {
            ["김예시"] = [Row("김예시", "주무관", "예시시 / 총무과")],
        });

        var outcome = await GroupNoteDispatcher.RunAsync([Kim], "안내", null, false, log, fake);

        Assert.Equal(GroupNoteResult.Prepared, outcome.Result);
        Assert.False(outcome.Attempted);
        Assert.Equal(0, fake.SendCount);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task 창이_닫히지_않으면_결과_불명으로_남기고_시도한_것으로_본다()
    {
        var log = new FakeLog();
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>
        {
            ["김예시"] = [Row("김예시", "주무관", "예시시 / 총무과")],
        })
        { SendResult = new SendOutcome(SendStatus.StillOpen, "창이 닫히지 않음") };

        var outcome = await GroupNoteDispatcher.RunAsync([Kim], "안내", null, true, log, fake);

        Assert.Equal(GroupNoteResult.Uncertain, outcome.Result);
        Assert.True(outcome.Attempted);
        Assert.Equal(DispatchStatus.StillOpen, Assert.Single(log.Entries).Status);
    }

    [Fact]
    public async Task 표시_정보가_같은_대상이_겹치면_시작하지_않는다()
    {
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>());
        var outcome = await GroupNoteDispatcher.RunAsync([Kim, Kim with { Key = "9" }], "안내", null, true, new FakeLog(), fake);
        Assert.Equal(GroupNoteResult.Stopped, outcome.Result);
        Assert.Equal(0, fake.EnsureCount);
    }

    [Fact]
    public async Task 스페셜채널_보고는_직접입력한_개설자에게도_발송되고_지시자가_복호화한다()
    {
        var root = Path.Combine(Path.GetTempPath(), "ontalk-saide-gn-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var now = new DateTimeOffset(2026, 12, 2, 14, 0, 0, KoreanNoteTime.SeoulOffset);
            // 개설자(관리자·지시자)는 프로필을 '주무관' / '총무과'로 짧게 직접 입력했다.
            var creator = new ChannelUserProfile("admin01", "홍관리", "주무관", ["총무과"]);
            var reporterOrg = new ContactPerson("r1", "임보고", "지방행정주사보/주무관", ["예시시", "행정국", "총무과"]);
            var cid = Guid.NewGuid().ToString("N");
            var channel = new SpecialChannel(
                cid, "점검 채널", "", ChannelStatus.Active, 1, 1, ChannelCrypto.GenerateChannelKey(),
                creator.LoginId, creator.DisplayIdentity, creator.Name, now, now,
                [
                    creator.ToMember(cid, ChannelRole.Admin | ChannelRole.Director, isCreator: true),
                    ChannelMember.FromContactPerson(cid, reporterOrg, ChannelRole.Reporter),
                ]);

            // 지시자(개설자) 쪽: 채널과 지시를 보관하고 지시를 발송한다.
            using var dirStore = ProfileStore.Open(root, creator.LoginId);
            dirStore.SaveChannel(channel);
            var directive = new ChannelDirective(
                Guid.NewGuid().ToString("N"), cid, creator.DisplayIdentity, creator.LoginId, creator.Name,
                "점검 지시", "보고 바랍니다.", DirectivePriority.Normal, null, DirectiveStatus.Open,
                SyncState.Sent, 1, [], [], now, now);
            dirStore.SaveDirective(directive);
            var syncPkt = ChannelProtocol.BuildChannelSync(channel, creator, now);
            var dirPkt = ChannelProtocol.BuildDirectiveUpsert(channel, directive, creator, now);

            // 보고자 쪽: 초대·지시 쪽지를 열고, 프로필을 '주무관' / '총무과'로 짧게 입력했다.
            using var repStore = ProfileStore.Open(root, "rep01");
            Assert.Equal(ChannelIngestStatus.Applied, repStore.IngestChannelPacket(syncPkt.NoteBody, "홍관리", null, now).Status);
            Assert.Equal(ChannelIngestStatus.Applied, repStore.IngestChannelPacket(dirPkt.NoteBody, "홍관리", null, now).Status);
            var me = new ChannelUserProfile("rep01", "임보고", "주무관", ["총무과"]);
            var repChannel = repStore.GetChannel(cid)!;
            var myMember = repChannel.FindMember(me)!;
            var report = new ChannelReport(
                ChannelReport.BuildId(directive.Id, myMember.DisplayIdentity), directive.Id, cid,
                myMember.DisplayIdentity, me.LoginId, myMember.Name, myMember.Title, myMember.OrgLabel,
                ReportStatus.Submitted, "처리 완료했습니다.", "", SyncState.PendingSend, 1, [], now, now, null, now);
            var pkt = ChannelProtocol.BuildReportSubmit(repChannel, report, me, now.AddMinutes(1));
            var recipients = ChannelProtocol.RecipientsForReportSubmit(repChannel, repStore.GetDirective(directive.Id)!, me);
            Assert.Equal("홍관리", Assert.Single(recipients).Name);

            // 온톡 '받는 사람 추가' 검색에는 실제 조직도 값(긴 직급·전체 소속)이 나온다.
            IReadOnlyDictionary<string, IReadOnlyList<PersonRow>> directory = new Dictionary<string, IReadOnlyList<PersonRow>>
            {
                ["홍관리"] = [Row("홍관리", "지방행정주사/주무관", "예시시 / 행정국 / 총무과")],
            };

            // 수정 전 동작(엄격 일치만): 수신자를 찾지 못해 멈춘다.
            var strict = await GroupNoteDispatcher.RunAsync(recipients, pkt.NoteBody, null, true, new FakeLog(), new FakeAutomation(directory));
            Assert.Equal(GroupNoteResult.Stopped, strict.Result);
            Assert.Contains("찾지 못해", strict.Message);

            // 수정 후: 스페셜 채널 보조 매칭으로 발송된다.
            var log = new FakeLog();
            var fake = new FakeAutomation(directory);
            var sent = await GroupNoteDispatcher.RunAsync(recipients, pkt.NoteBody, null, true, log, fake,
                fallbackMatch: ChannelProtocol.LooseRecipientMatch);
            Assert.Equal(GroupNoteResult.Sent, sent.Result);
            Assert.Equal(1, fake.SendCount);
            var entry = Assert.Single(log.Entries);
            Assert.Equal(["홍관리"], entry.Names);

            // 지시자가 받은 쪽지를 열면 보고가 반영된다(보고 대상자 거부 없음).
            var received = dirStore.IngestChannelPacket(entry.Body, "임보고", null, now.AddMinutes(2));
            Assert.Equal(ChannelIngestStatus.Applied, received.Status);
            Assert.Equal(ReportStatus.Submitted, dirStore.GetReport(report.Id)!.Status);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task 보조_매칭도_후보가_둘이면_멈춘다()
    {
        var typed = new ContactPerson("sc:x", "홍관리", "주무관", ["총무과"]);
        var fake = new FakeAutomation(new Dictionary<string, IReadOnlyList<PersonRow>>
        {
            ["홍관리"] =
            [
                Row("홍관리", "지방행정주사/주무관", "예시시 / 행정국 / 총무과"),
                Row("홍관리", "지방행정주사보/주무관", "예시구 / 총무과"),
            ],
        });
        var outcome = await GroupNoteDispatcher.RunAsync([typed], "안내", null, true, new FakeLog(), fake,
            fallbackMatch: ChannelProtocol.LooseRecipientMatch);
        Assert.Equal(GroupNoteResult.Stopped, outcome.Result);
        Assert.Contains("2명", outcome.Message);
        Assert.Equal(0, fake.SendCount);
    }

    private static PersonRow Row(string name, string title, string detail) =>
        new(name, title, [detail], new AccNode(AccNode.ListItem, name, "", 0, []));

    private sealed class FakeLog : IDispatchLog
    {
        public List<(IReadOnlyList<string> Names, string Body, DateTime? ReserveAt, DispatchStatus? Status)> Entries { get; } = [];

        public long BeginDispatch(IReadOnlyList<string> recipientNames, string body, DateTime? reserveAt, DateTimeOffset at)
        {
            Entries.Add((recipientNames.ToList(), body, reserveAt, null));
            return Entries.Count;
        }

        public void FinishDispatch(long id, DispatchStatus status, string detail) =>
            Entries[(int)id - 1] = Entries[(int)id - 1] with { Status = status };
    }

    private sealed class FakeAutomation(IReadOnlyDictionary<string, IReadOnlyList<PersonRow>> directory) : IPersonalizedAutomation
    {
        private ComposeState _state = new([], "", 0, 4000, false, false, default);
        public int EnsureCount { get; private set; }
        public int SendCount { get; private set; }
        public int ClosedSearchCount { get; private set; }
        public SendOutcome SendResult { get; set; } = new(SendStatus.WindowClosed, "");

        public (ActionStatus Status, IntPtr ComposeWindow) EnsureEmptyNewComposeWindow()
        {
            EnsureCount++;
            _state = new([], "", 0, 4000, false, false, default);
            return (ActionStatus.Ok, new IntPtr(100));
        }

        public ComposeState? ReadCompose(IntPtr compose) => _state;

        public SearchOutcome SearchRecipient(IntPtr compose, string name) =>
            new(ActionStatus.Ok, new IntPtr(900), directory.GetValueOrDefault(name, []));

        public ActionStatus AddRecipient(IntPtr compose, IntPtr search, PersonRow person)
        {
            _state = _state with { Recipients = [.. _state.Recipients, person.Name] };
            return ActionStatus.Ok;
        }

        public void CloseUserSearchWindow(IntPtr search) => ClosedSearchCount++;

        public ApplyResult ApplyBody(IntPtr compose, string body, string? expectedCurrentBody)
        {
            var normalized = body.Replace("\r\n", "\n");
            _state = _state with { Body = normalized, UsedBytes = NoteBytes.Count(normalized) };
            return new ApplyResult(ApplyStatus.Applied, _state);
        }

        public ActionStatus SetReservation(IntPtr compose, DateTime when)
        {
            _state = _state with { Reservation = when };
            return ActionStatus.Ok;
        }

        public List<string> AttachedPaths { get; } = [];
        public ActionStatus AttachResult { get; set; } = ActionStatus.Ok;
        public bool? SmsRequested { get; private set; }

        public ActionStatus AttachFile(IntPtr compose, string path)
        {
            if (AttachResult != ActionStatus.Ok) return AttachResult;
            AttachedPaths.Add(path);
            _state = _state with { Attachments = [.. _state.Attachments, Path.GetFileName(path)] };
            return ActionStatus.Ok;
        }

        public ActionStatus SetSms(IntPtr compose, bool on)
        {
            SmsRequested = on;
            _state = _state with { SmsChecked = on };
            return ActionStatus.Ok;
        }

        public SendOutcome Send(IntPtr compose, ExpectedCompose expected)
        {
            SendCount++;
            return ComposeActions.Difference(_state, expected) is { } diff ? new SendOutcome(SendStatus.Mismatch, diff) : SendResult;
        }
    }
}

public sealed class SnippetBriefTests
{
    [Fact]
    public void 목록용_요약은_공백을_줄이고_50자에서_자른다()
    {
        Assert.Equal("짧은 글", Snippet.Brief("짧은\r\n\r\n   글"));
        var brief = Snippet.Brief(string.Concat(Enumerable.Repeat("가나다라마", 20)));
        Assert.Equal(51, brief.Length);
        Assert.EndsWith("…", brief);
    }

    [Fact]
    public void 이모지_가운데를_자르지_않는다()
    {
        var text = new string('가', 49) + "😀뒤";
        var brief = Snippet.Brief(text);
        Assert.Equal(new string('가', 49) + "…", brief);
    }
}
