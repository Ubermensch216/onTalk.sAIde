using System.Text;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.Tests;

public sealed class ChannelStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ontalk-saide-ch-storage", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 15, 0, 0, KoreanNoteTime.SeoulOffset);

    [Fact]
    public void 스페셜채널_첨부파일_암호화_보관과_SHA256_무결성_검증이_동작한다()
    {
        using var store = ProfileStore.Open(_root, "user1");
        var admin = new ChannelUserProfile("user1", "김관리", "과장", ["기획과"]);
        var cid = Guid.NewGuid().ToString("N");
        var ch = new SpecialChannel(cid, "첨부테스트", "", ChannelStatus.Active, 1, 1, ChannelCrypto.GenerateChannelKey(),
            admin.LoginId, admin.DisplayIdentity, admin.Name, Now, Now,
            [admin.ToMember(cid, ChannelRole.Admin | ChannelRole.Director | ChannelRole.Reporter, true)]);
        store.SaveChannel(ch);

        var rawData = Encoding.UTF8.GetBytes("스페셜 채널 처리 결과 증빙 데이터 12345");
        var tempFile = Path.Combine(_root, "증빙.txt");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(tempFile, rawData);
        var meta = ChannelAttachmentMeta.FromFile(tempFile);

        var dir = new ChannelDirective("d1", cid, admin.DisplayIdentity, admin.LoginId, admin.Name,
            "증빙 제출", "첨부 확인", DirectivePriority.Normal, null, DirectiveStatus.Open, SyncState.Sent, 1, [], [meta], Now, Now);
        store.SaveDirective(dir);

        var attachments = store.GetChannelAttachments("Directive", "d1");
        var att = Assert.Single(attachments);
        Assert.False(att.Stored);

        // 해시가 다른 파일을 가져오려 하면 거부
        Assert.Throws<InvalidDataException>(() => store.StoreChannelAttachment(att.Id, Encoding.UTF8.GetBytes("변조된 파일")));

        // 일치하는 파일 보관 후 복호화 읽기 성공
        var stored = store.StoreChannelAttachment(att.Id, rawData);
        Assert.True(stored.Stored);
        Assert.Equal(rawData, store.ReadChannelAttachment(stored.Id));
    }

    [Fact]
    public void 조직도_캐시와_사용자_프로필이_재시작_후에도_유지된다()
    {
        using (var store = ProfileStore.Open(_root, "user1"))
        {
            store.SaveChannelUserProfile("이담당", "주무관", ["총무과", "서무팀"], Now);
            store.MergeOrgCache([
                new ContactPerson("k1", "박직원", "주무관", ["총무과"]),
                new ContactPerson("k2", "최직원", "팀장", ["재무과"]),
            ], Now);
        }

        using var reopened = ProfileStore.Open(_root, "user1");
        var profile = reopened.GetChannelUserProfile();
        Assert.True(profile.IsConfigured);
        Assert.Equal("이담당", profile.Name);
        Assert.Equal(["총무과", "서무팀"], profile.Organization);
        Assert.Equal(2, reopened.GetOrgCache().Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
