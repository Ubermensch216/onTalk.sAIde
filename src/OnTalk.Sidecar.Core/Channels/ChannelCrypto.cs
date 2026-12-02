using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OnTalk.Sidecar.Core.Channels;

public enum ChannelDecodeStatus
{
    Ok,
    NotSpecialChannel,
    InvalidFormat,
    UnsupportedVersion,
    UnknownChannel,
    KeyMismatchOrTampered,
}

public sealed record ChannelPacketHeader(
    string ChannelShortId,
    ChannelPacketType PacketType,
    int Part,
    int Total,
    string PayloadBase64);

public sealed record ChannelDecodeResult(
    ChannelDecodeStatus Status,
    ChannelPacketHeader? Header,
    ushort KeyVersion,
    string? Json,
    string Error);

/// <summary>
/// 온톡 쪽지 본문(최대 4,000 Bytes)에 수납되는 스페셜 채널 전용 인코딩/암호화(SC1) 코덱.
/// GZip 압축 + AES-256-GCM(AAD 바인딩) + Base64Url로 구성되어 일반 온톡 쪽지 창에서는 원문을 해독할 수 없다.
/// </summary>
public static partial class ChannelCrypto
{
    public const byte CurrentFormatVersion = 1;
    public const byte WrapModeChannelKey = 0;
    public const byte WrapModeEnvelopeKey = 1;
    public const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderBytesLength = 1 + 1 + 2 + NonceLength + TagLength; // 32 bytes

    public const string NoticeLine = "[스페셜채널 전용 데이터 · onTalk.sAIde에서 확인하세요]";
    public const string EndMarker = "[/SC1]";

    // 스페셜 채널 초대/동기화 패킷(CH_SYNC)을 일반 온톡 쪽지에서 해독 불가하도록 래핑하는 프로토콜 고정 시드.
    private static readonly byte[] ProtocolSeed =
        "OnTalk.sAIde::SpecialChannel::SC1::EnvelopeSeed::v1::2026"u8.ToArray();

    [GeneratedRegex(@"\[SC1:([A-Za-z0-9]{4,16}):([A-Z]{2}):(\d+)/(\d+)\]\s*([A-Za-z0-9\-_=\s]+?)\s*\[/SC1\]",
        RegexOptions.Singleline)]
    private static partial Regex PacketRegex();

    public static byte[] GenerateChannelKey() => RandomNumberGenerator.GetBytes(KeyLength);

    public static bool IsSpecialChannelNote(string? body) =>
        !string.IsNullOrEmpty(body) &&
        body.Contains("[SC1:", StringComparison.Ordinal) &&
        body.Contains(EndMarker, StringComparison.Ordinal);

    public static bool TryParseHeader(string? body, out ChannelPacketHeader? header)
    {
        header = null;
        if (!IsSpecialChannelNote(body)) return false;
        // 온톡/Chromium 렌더링 중 삽입될 수 있는 보이지 않는 공백 문자 제거
        var cleaned = body!
            .Replace("\u200B", "", StringComparison.Ordinal)
            .Replace("\uFEFF", "", StringComparison.Ordinal)
            .Replace("\u00A0", " ", StringComparison.Ordinal);
        var match = PacketRegex().Match(cleaned);
        if (!match.Success) return false;
        if (!ChannelRoleLabels.TryParsePacketType(match.Groups[2].Value, out var type)) return false;
        if (!int.TryParse(match.Groups[3].Value, out var part) ||
            !int.TryParse(match.Groups[4].Value, out var total) ||
            part < 1 || total < 1 || part > total)
        {
            return false;
        }
        var b64 = string.Concat(match.Groups[5].Value.Where(c => !char.IsWhiteSpace(c)));
        if (b64.Length == 0) return false;
        header = new ChannelPacketHeader(match.Groups[1].Value.ToUpperInvariant(), type, part, total, b64);
        return true;
    }

    public static (string NoteBody, int ByteCount) EncodeEnvelope(
        string channelId,
        ChannelPacketType type,
        ushort keyVersion,
        string json,
        string? orgPassphrase = null)
    {
        var shortId = ChannelIdentityHelper.ShortChannelId(channelId);
        var key = DeriveEnvelopeKey(shortId, orgPassphrase);
        return EncodeCore(shortId, type, keyVersion, WrapModeEnvelopeKey, key, json);
    }

    public static (string NoteBody, int ByteCount) EncodeChannel(
        string channelId,
        ChannelPacketType type,
        ushort keyVersion,
        byte[] channelKey,
        string json)
    {
        if (channelKey.Length != KeyLength)
            throw new ArgumentException($"채널 키는 {KeyLength}바이트여야 합니다.", nameof(channelKey));
        var shortId = ChannelIdentityHelper.ShortChannelId(channelId);
        var derived = DeriveChannelMessageKey(channelKey, shortId, keyVersion);
        return EncodeCore(shortId, type, keyVersion, WrapModeChannelKey, derived, json);
    }

    public static ChannelDecodeResult Decode(
        string? noteBody,
        Func<string, ushort, byte[]?> resolveChannelKey,
        string? orgPassphrase = null)
    {
        if (!IsSpecialChannelNote(noteBody))
            return new(ChannelDecodeStatus.NotSpecialChannel, null, 0, null, "스페셜 채널 패킷이 아닙니다.");

        if (!TryParseHeader(noteBody, out var header) || header is null)
            return new(ChannelDecodeStatus.InvalidFormat, null, 0, null, "스페셜 채널 패킷 형식이 손상되었습니다.");

        if (header.Total != 1 || header.Part != 1)
            return new(ChannelDecodeStatus.UnsupportedVersion, header, 0, null, "분할 패킷은 아직 지원하지 않습니다.");

        byte[] raw;
        try
        {
            raw = DecodeBase64Url(header.PayloadBase64);
        }
        catch (FormatException)
        {
            return new(ChannelDecodeStatus.InvalidFormat, header, 0, null, "패킷 본문 인코딩이 올바르지 않습니다.");
        }

        if (raw.Length < HeaderBytesLength)
            return new(ChannelDecodeStatus.InvalidFormat, header, 0, null, "패킷 길이가 너무 짧습니다.");

        var formatVer = raw[0];
        if (formatVer != CurrentFormatVersion)
            return new(ChannelDecodeStatus.UnsupportedVersion, header, 0, null, $"지원하지 않는 패킷 버전(v{formatVer})입니다.");

        var wrapMode = raw[1];
        var keyVersion = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(2, 2));
        var nonce = raw.AsSpan(4, NonceLength);
        var tag = raw.AsSpan(4 + NonceLength, TagLength);
        var ciphertext = raw.AsSpan(HeaderBytesLength);

        byte[] key;
        if (wrapMode == WrapModeEnvelopeKey)
        {
            if (header.PacketType != ChannelPacketType.ChannelSync)
                return new(ChannelDecodeStatus.KeyMismatchOrTampered, header, keyVersion, null, "초대 래핑 모드는 채널 동기화 패킷에만 허용됩니다.");
            key = DeriveEnvelopeKey(header.ChannelShortId, orgPassphrase);
        }
        else if (wrapMode == WrapModeChannelKey)
        {
            var channelKey = resolveChannelKey(header.ChannelShortId, keyVersion);
            if (channelKey is null || channelKey.Length != KeyLength)
                return new(ChannelDecodeStatus.UnknownChannel, header, keyVersion, null, "등록되지 않은 채널이거나 일치하는 채널 키가 없습니다.");
            key = DeriveChannelMessageKey(channelKey, header.ChannelShortId, keyVersion);
        }
        else
        {
            return new(ChannelDecodeStatus.InvalidFormat, header, keyVersion, null, "알 수 없는 암호화 모드입니다.");
        }

        var aad = BuildAad(header.ChannelShortId, header.PacketType.ToShortCode(), header.Part, header.Total, formatVer, wrapMode, keyVersion);
        var compressed = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, compressed, aad);
        }
        catch (CryptographicException)
        {
            return new(ChannelDecodeStatus.KeyMismatchOrTampered, header, keyVersion, null, "채널 키가 다르거나 패킷이 변조되었습니다.");
        }

        try
        {
            var json = DecompressUtf8(compressed);
            return new(ChannelDecodeStatus.Ok, header, keyVersion, json, "");
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
        {
            return new(ChannelDecodeStatus.InvalidFormat, header, keyVersion, null, "압축 해제에 실패했습니다: " + ex.Message);
        }
    }

    private static (string NoteBody, int ByteCount) EncodeCore(
        string shortId,
        ChannelPacketType type,
        ushort keyVersion,
        byte wrapMode,
        byte[] derivedKey,
        string json)
    {
        var typeCode = type.ToShortCode();
        var compressed = CompressUtf8(json);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var tag = new byte[TagLength];
        var ciphertext = new byte[compressed.Length];
        var aad = BuildAad(shortId, typeCode, 1, 1, CurrentFormatVersion, wrapMode, keyVersion);

        using (var aes = new AesGcm(derivedKey, TagLength))
        {
            aes.Encrypt(nonce, compressed, ciphertext, tag, aad);
        }

        var raw = new byte[HeaderBytesLength + ciphertext.Length];
        raw[0] = CurrentFormatVersion;
        raw[1] = wrapMode;
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(2, 2), keyVersion);
        nonce.CopyTo(raw.AsSpan(4, NonceLength));
        tag.CopyTo(raw.AsSpan(4 + NonceLength, TagLength));
        ciphertext.CopyTo(raw.AsSpan(HeaderBytesLength));

        var b64 = WrapLines(EncodeBase64Url(raw), 76);
        var body = $"{NoticeLine}\n[SC1:{shortId}:{typeCode}:1/1]\n{b64}\n{EndMarker}";
        return (body, NoteBytes.Count(body));
    }

    private static string WrapLines(string text, int width)
    {
        if (text.Length <= width) return text;
        var sb = new StringBuilder(text.Length + (text.Length / width));
        for (var i = 0; i < text.Length; i += width)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(text, i, Math.Min(width, text.Length - i));
        }
        return sb.ToString();
    }

    private static byte[] DeriveEnvelopeKey(string shortId, string? orgPassphrase)
    {
        var ikm = string.IsNullOrEmpty(orgPassphrase)
            ? ProtocolSeed
            : SHA256.HashData([.. ProtocolSeed, .. Encoding.UTF8.GetBytes("|" + orgPassphrase)]);
        var info = Encoding.UTF8.GetBytes($"SC1:ENV:{shortId}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, KeyLength, info: info);
    }

    private static byte[] DeriveChannelMessageKey(byte[] channelKey, string shortId, ushort keyVersion)
    {
        var info = Encoding.UTF8.GetBytes($"SC1:MSG:{shortId}:v{keyVersion}");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, channelKey, KeyLength, info: info);
    }

    private static byte[] BuildAad(string shortId, string typeCode, int part, int total, byte formatVer, byte wrapMode, ushort keyVersion) =>
        Encoding.UTF8.GetBytes($"SC1|{shortId}|{typeCode}|{part}/{total}|{formatVer}|{wrapMode}|{keyVersion}");

    private static byte[] CompressUtf8(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(utf8);
        }
        return output.ToArray();
    }

    private static string DecompressUtf8(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        // 압축 폭탄 방지: 단일 쪽지 원문 JSON은 최대 256KB로 제한
        const int maxBytes = 256 * 1024;
        var buffer = new byte[4096];
        var total = 0;
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("복호화된 데이터 크기가 허용 한도를 초과했습니다.");
            output.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static string EncodeBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] DecodeBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        var pad = (4 - (s.Length % 4)) % 4;
        if (pad > 0) s += new string('=', pad);
        return Convert.FromBase64String(s);
    }
}
