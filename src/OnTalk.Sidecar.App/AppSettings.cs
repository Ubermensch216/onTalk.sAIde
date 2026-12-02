using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App;

/// <summary>사용자가 연결을 확인한 온톡 계정 목록. 쪽지 내용은 여기에 저장하지 않는다.</summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OnTalk.sAIde", "settings.json");

    public List<string> ConfirmedAccounts { get; set; } = [];

    /// <summary>패널을 접어 두었는지. 다음 실행 때 같은 모양으로 시작한다.</summary>
    public bool Collapsed { get; set; }

    /// <summary>패널 접기/펴기 단축키(<c>Ctrl+Shift+Space</c> 꼴). 비어 있으면 기본 조합을 쓴다.</summary>
    public string HotkeyText { get; set; } = "";

    /// <summary>요약·할 일 후보·AI 초안에 쓰는 Ollama 모델. 비어 있으면 기본 모델을 쓴다.</summary>
    public string AnalysisModel { get; set; } = "";

    /// <summary>뜻 검색에 쓰는 Ollama 임베딩 모델. 비어 있으면 기본 모델을 쓴다.</summary>
    public string EmbeddingModel { get; set; } = "";

    /// <summary>스페셜 채널 개설 권한 정책 ("AdminOnly" 또는 "AllUsers"). 1차 기본값은 AdminOnly.</summary>
    public string ChannelCreationMode { get; set; } = nameof(ChannelCreationPolicy.AdminOnly);

    /// <summary>AdminOnly 정책에서 스페셜 채널을 개설할 수 있는 온톡 계정 ID 목록.</summary>
    public List<string> ChannelAdminIds { get; set; } = [];

    /// <summary>스페셜 채널 초대(CH_SYNC) 래핑용 선택 기관 공통 암호문(비어 있으면 기본 프로토콜 키 사용).</summary>
    public string ChannelOrgPassphrase { get; set; } = "";

    [JsonIgnore]
    public ChannelCreationPolicy CreationPolicy
    {
        get => Enum.TryParse<ChannelCreationPolicy>(ChannelCreationMode, true, out var p) ? p : ChannelCreationPolicy.AdminOnly;
        set => ChannelCreationMode = value.ToString();
    }

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            // 설정이 깨졌으면 계정 확인을 다시 받는다. 쪽지 저장소에는 영향이 없다.
            return new AppSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(this);
        var temp = FilePath + ".tmp";

        // Windows 실시간 검사(Defender/보안 솔루션)가 방금 쓴 .tmp 파일을 수 밀리초간 잠그면
        // File.Move가 UnauthorizedAccessException으로 실패할 수 있어 짧게 재시도 후 직접 쓰기로 폴백한다.
        Exception? lastError = null;
        try
        {
            File.WriteAllText(temp, json);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(FilePath) && (File.GetAttributes(FilePath) & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(FilePath, FileAttributes.Normal);
                    }
                    File.Move(temp, FilePath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    lastError = ex;
                    Thread.Sleep(40 * (attempt + 1));
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            lastError = ex;
        }

        // .tmp 이동이 보안 프로그램 등에 의해 막힌 경우 대상 파일에 직접 기록한다.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(FilePath) && (File.GetAttributes(FilePath) & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(FilePath, FileAttributes.Normal);
                }
                File.WriteAllText(FilePath, json);
                TryDeleteTemp(temp);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastError = ex;
                Thread.Sleep(40 * (attempt + 1));
            }
        }

        throw lastError ?? new IOException("설정을 저장하지 못했습니다.");
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // 임시 파일 정리에 실패해도 본 설정 저장은 완료되었으므로 무시한다.
        }
    }
}
