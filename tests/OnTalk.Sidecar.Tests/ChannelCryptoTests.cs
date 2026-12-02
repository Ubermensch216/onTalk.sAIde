using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.Tests;

public sealed class ChannelCryptoTests
{
    [Fact]
    public void 채널키_암호화_복호화_왕복이_정확하고_평문이_노출되지_않는다()
    {
        var channelId = Guid.NewGuid().ToString("N");
        var key = ChannelCrypto.GenerateChannelKey();
        var json = """{"mid":"m1","tt":"보안 점검 지시","ct":"전 부서 PC 보안 패치 결과를 금요일까지 보고하세요."}""";

        var (noteBody, byteCount) = ChannelCrypto.EncodeChannel(channelId, ChannelPacketType.DirectiveUpsert, 1, key, json);

        Assert.True(ChannelCrypto.IsSpecialChannelNote(noteBody));
        Assert.True(byteCount <= NoteBytes.Limit);
        Assert.DoesNotContain("보안 점검 지시", noteBody);
        Assert.DoesNotContain("패치 결과", noteBody);

        var decoded = ChannelCrypto.Decode(noteBody, (shortId, kv) =>
            shortId == ChannelIdentityHelper.ShortChannelId(channelId) && kv == 1 ? key : null);

        Assert.Equal(ChannelDecodeStatus.Ok, decoded.Status);
        Assert.Equal(ChannelPacketType.DirectiveUpsert, decoded.Header!.PacketType);
        Assert.Equal(1, decoded.KeyVersion);
        Assert.Equal(json, decoded.Json);
    }

    [Fact]
    public void 다른_채널키나_변조된_패킷은_복호화가_차단된다()
    {
        var channelId = Guid.NewGuid().ToString("N");
        var key = ChannelCrypto.GenerateChannelKey();
        var wrongKey = ChannelCrypto.GenerateChannelKey();
        var (noteBody, _) = ChannelCrypto.EncodeChannel(channelId, ChannelPacketType.ReportSubmit, 1, key, """{"tx":"완료"}""");

        var wrong = ChannelCrypto.Decode(noteBody, (_, _) => wrongKey);
        Assert.Equal(ChannelDecodeStatus.KeyMismatchOrTampered, wrong.Status);

        var unknown = ChannelCrypto.Decode(noteBody, (_, _) => null);
        Assert.Equal(ChannelDecodeStatus.UnknownChannel, unknown.Status);

        // 헤더의 패킷 타입을 위조하면 AAD 불일치로 거부된다
        var tamperedHeader = noteBody.Replace(":RP:1/1]", ":RV:1/1]", StringComparison.Ordinal);
        var tampered = ChannelCrypto.Decode(tamperedHeader, (_, _) => key);
        Assert.Equal(ChannelDecodeStatus.KeyMismatchOrTampered, tampered.Status);
    }

    [Fact]
    public void 일반_쪽지는_스페셜채널_아님으로_판정된다()
    {
        var result = ChannelCrypto.Decode("안녕하세요. 내일 회의 자료 공유드립니다.", (_, _) => null);
        Assert.Equal(ChannelDecodeStatus.NotSpecialChannel, result.Status);
    }

    [Fact]
    public void 채널동기화_래핑모드는_CH_SYNC만_허용한다()
    {
        var channelId = Guid.NewGuid().ToString("N");
        var (noteBody, _) = ChannelCrypto.EncodeEnvelope(channelId, ChannelPacketType.ChannelSync, 1, """{"nm":"테스트채널"}""");

        var ok = ChannelCrypto.Decode(noteBody, (_, _) => null);
        Assert.Equal(ChannelDecodeStatus.Ok, ok.Status);
        Assert.Equal("""{"nm":"테스트채널"}""", ok.Json);

        // 래핑 모드로 위장한 DIR_UPSERT 헤더는 거부
        var spoofed = noteBody.Replace(":CH:1/1]", ":DR:1/1]", StringComparison.Ordinal);
        var rejected = ChannelCrypto.Decode(spoofed, (_, _) => null);
        Assert.Equal(ChannelDecodeStatus.KeyMismatchOrTampered, rejected.Status);
    }

    [Fact]
    public void GZip_압축으로_긴_한글_보고도_4000바이트_이내로_인코딩된다()
    {
        var channelId = Guid.NewGuid().ToString("N");
        var key = ChannelCrypto.GenerateChannelKey();
        var longText = string.Concat(Enumerable.Repeat("점검 항목 확인 완료하였으며 이상 없음. ", 80));
        var json = $$"""{"mid":"m99","tx":"{{longText}}"}""";

        Assert.True(NoteBytes.Count(json) > 4000);
        var (noteBody, byteCount) = ChannelCrypto.EncodeChannel(channelId, ChannelPacketType.ReportSubmit, 1, key, json);

        Assert.True(byteCount <= NoteBytes.Limit, $"Expected <= 4000 bytes, got {byteCount}");
        var decoded = ChannelCrypto.Decode(noteBody, (_, _) => key);
        Assert.Equal(ChannelDecodeStatus.Ok, decoded.Status);
        Assert.Equal(json, decoded.Json);
    }
}
