using System.Security.Cryptography;
using System.Text;

namespace OnTalk.Sidecar.Core.Channels;

/// <summary>채널 개설 권한 정책. 1차는 AdminOnly, 추후 AllUsers로 전환하면 전체 사용자가 자기 채널을 개설한다.</summary>
public enum ChannelCreationPolicy
{
    AdminOnly,
    AllUsers,
}

[Flags]
public enum ChannelRole
{
    None = 0,
    Reporter = 1,
    Director = 2,
    Admin = 4,
}

public enum ChannelStatus
{
    Active,
    Archived,
    Deleted,
}

public enum DirectiveStatus
{
    Draft,
    Open,
    Closed,
    Canceled,
}

public enum DirectivePriority
{
    Normal,
    Urgent,
}

public enum ReportStatus
{
    Unread,
    Read,
    InProgress,
    Submitted,
    RevisionRequested,
    Approved,
}

public enum SyncState
{
    LocalDraft,
    PendingSend,
    Sent,
    Received,
}

public enum ChannelPacketType
{
    ChannelSync,
    DirectiveUpsert,
    ReportSubmit,
    ReportReview,
}

public static class ChannelRoleLabels
{
    public static string FormatKorean(this ChannelRole roles, bool isCreator = false)
    {
        var parts = new List<string>(3);
        if (roles.HasFlag(ChannelRole.Admin)) parts.Add(isCreator ? "개설자(관리자)" : "관리자");
        if (roles.HasFlag(ChannelRole.Director)) parts.Add("지시자");
        if (roles.HasFlag(ChannelRole.Reporter)) parts.Add("보고자");
        return parts.Count > 0 ? string.Join(" · ", parts) : "역할 없음";
    }

    public static string ToKorean(this ReportStatus status) => status switch
    {
        ReportStatus.Unread => "미확인",
        ReportStatus.Read => "확인",
        ReportStatus.InProgress => "처리중",
        ReportStatus.Submitted => "보고완료",
        ReportStatus.RevisionRequested => "보완요청",
        ReportStatus.Approved => "확인완료",
        _ => status.ToString(),
    };

    public static string ToKorean(this DirectiveStatus status) => status switch
    {
        DirectiveStatus.Draft => "임시저장",
        DirectiveStatus.Open => "진행중",
        DirectiveStatus.Closed => "마감",
        DirectiveStatus.Canceled => "취소",
        _ => status.ToString(),
    };

    public static string ToKorean(this DirectivePriority priority) => priority switch
    {
        DirectivePriority.Urgent => "긴급",
        _ => "일반",
    };

    public static string ToKorean(this ChannelStatus status) => status switch
    {
        ChannelStatus.Active => "활성",
        ChannelStatus.Archived => "보관",
        ChannelStatus.Deleted => "삭제",
        _ => status.ToString(),
    };

    public static string ToKorean(this SyncState state) => state switch
    {
        SyncState.LocalDraft => "임시저장",
        SyncState.PendingSend => "발송 대기",
        SyncState.Sent => "발송됨",
        SyncState.Received => "수신됨",
        _ => state.ToString(),
    };

    public static string ToShortCode(this ChannelPacketType type) => type switch
    {
        ChannelPacketType.ChannelSync => "CH",
        ChannelPacketType.DirectiveUpsert => "DR",
        ChannelPacketType.ReportSubmit => "RP",
        ChannelPacketType.ReportReview => "RV",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static bool TryParsePacketType(string code, out ChannelPacketType type)
    {
        switch (code)
        {
            case "CH": type = ChannelPacketType.ChannelSync; return true;
            case "DR": type = ChannelPacketType.DirectiveUpsert; return true;
            case "RP": type = ChannelPacketType.ReportSubmit; return true;
            case "RV": type = ChannelPacketType.ReportReview; return true;
            default: type = default; return false;
        }
    }
}

public static class ChannelIdentityHelper
{
    /// <summary>ContactPerson.DisplayIdentity와 동일한 규칙으로 표시 식별 해시를 계산한다.</summary>
    public static string ComputeDisplayIdentity(string name, string title, IReadOnlyList<string> organization) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            name.Trim() + "\n" + title.Trim() + "\n" + string.Join("\n", organization.Select(o => o.Trim())))));

    public static string ShortChannelId(string channelId)
    {
        var clean = channelId.Replace("-", "", StringComparison.Ordinal);
        return clean.Length >= 8 ? clean[..8].ToUpperInvariant() : clean.ToUpperInvariant();
    }
}

/// <summary>현재 로그인한 사용자의 스페셜 채널 프로필. 조직도 표시 정보와 본인 계정을 연결한다.</summary>
public sealed record ChannelUserProfile(
    string LoginId,
    string Name,
    string Title,
    IReadOnlyList<string> Organization)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Name);

    public string DisplayIdentity => IsConfigured
        ? ChannelIdentityHelper.ComputeDisplayIdentity(Name, Title, Organization)
        : "";

    public string OrgLabel => string.Join(" · ", Organization);

    public string SummaryLabel => IsConfigured
        ? $"{Name}{(string.IsNullOrWhiteSpace(Title) ? "" : " " + Title)}{(Organization.Count > 0 ? $" ({OrgLabel})" : "")}"
        : LoginId;

    public ChannelMember ToMember(string channelId, ChannelRole roles, bool isCreator) => new(
        channelId,
        DisplayIdentity.Length > 0 ? DisplayIdentity : $"login:{LoginId}",
        LoginId,
        Name.Length > 0 ? Name : LoginId,
        Title,
        Organization,
        roles,
        isCreator,
        Active: true);
}

/// <summary>스페셜 채널 참여자. 온톡 조직도 선택 인원을 그대로 매핑한다.</summary>
public sealed record ChannelMember(
    string ChannelId,
    string DisplayIdentity,
    string LoginId,
    string Name,
    string Title,
    IReadOnlyList<string> Organization,
    ChannelRole Roles,
    bool IsCreator,
    bool Active = true)
{
    public string OrgLabel => string.Join(" · ", Organization);
    public string RoleLabel => Roles.FormatKorean(IsCreator);

    public ContactPerson ToContactPerson() => new(
        Key: "sc:" + DisplayIdentity,
        Name: Name,
        Title: Title,
        Organization: Organization);

    public static ChannelMember FromContactPerson(
        string channelId,
        ContactPerson person,
        ChannelRole roles,
        bool isCreator = false,
        string loginId = "") => new(
            channelId,
            person.DisplayIdentity,
            loginId,
            person.Name,
            person.Title,
            person.Organization,
            roles,
            isCreator,
            Active: true);

    public bool Matches(ChannelUserProfile user)
    {
        if (!string.IsNullOrWhiteSpace(LoginId) && !string.IsNullOrWhiteSpace(user.LoginId) &&
            string.Equals(LoginId, user.LoginId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(DisplayIdentity) && !string.IsNullOrWhiteSpace(user.DisplayIdentity) &&
            string.Equals(DisplayIdentity, user.DisplayIdentity, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(user.Name)) return false;
        if (!string.Equals(Name.Trim(), user.Name.Trim(), StringComparison.Ordinal)) return false;

        // 온톡 조직도는 '상위기관 · 국 · 과'와 '지방행정주사/주무관' 형태인데, 사용자가 '주무관', '과'처럼 짧게 입력해도
        // 직급/소속이 부분 일치하면 같은 사람으로 매칭한다.
        var titleOk = string.IsNullOrWhiteSpace(user.Title) ||
                      string.IsNullOrWhiteSpace(Title) ||
                      Title.Contains(user.Title.Trim(), StringComparison.OrdinalIgnoreCase) ||
                      user.Title.Contains(Title.Trim(), StringComparison.OrdinalIgnoreCase);
        var orgOk = user.Organization.Count == 0 ||
                    Organization.Count == 0 ||
                    Organization.SequenceEqual(user.Organization, StringComparer.Ordinal) ||
                    user.Organization.Any(uo => Organization.Any(o =>
                        o.Contains(uo.Trim(), StringComparison.OrdinalIgnoreCase) ||
                        uo.Contains(o.Trim(), StringComparison.OrdinalIgnoreCase)));
        return titleOk && orgOk;
    }

    public bool MatchesIdentity(string identityOrLogin) =>
        string.Equals(DisplayIdentity, identityOrLogin, StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrWhiteSpace(LoginId) && string.Equals(LoginId, identityOrLogin, StringComparison.OrdinalIgnoreCase));
}

public sealed record SpecialChannel(
    string Id,
    string Name,
    string Description,
    ChannelStatus Status,
    int Revision,
    int KeyVersion,
    byte[] Key,
    string CreatorLoginId,
    string CreatorIdentity,
    string CreatorName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ChannelMember> Members)
{
    public string ShortId => ChannelIdentityHelper.ShortChannelId(Id);

    public ChannelMember? FindMember(ChannelUserProfile user)
    {
        var active = Members.Where(m => m.Active).ToList();
        // 1순위: 로그인 ID 또는 DisplayIdentity 정확 일치
        var exact = active.FirstOrDefault(m =>
            (!string.IsNullOrWhiteSpace(m.LoginId) && !string.IsNullOrWhiteSpace(user.LoginId) &&
             string.Equals(m.LoginId, user.LoginId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(m.DisplayIdentity) && !string.IsNullOrWhiteSpace(user.DisplayIdentity) &&
             string.Equals(m.DisplayIdentity, user.DisplayIdentity, StringComparison.OrdinalIgnoreCase)));
        if (exact is not null) return exact;

        // 2순위: 이름·직급·소속 유연 일치 (동명이인이 겹치지 않을 때만)
        var flexible = active.Where(m => m.Matches(user)).ToList();
        if (flexible.Count == 1) return flexible[0];

        // 3순위: 채널 내 유일한 이름 일치
        if (!string.IsNullOrWhiteSpace(user.Name))
        {
            var byName = active.Where(m => string.Equals(m.Name.Trim(), user.Name.Trim(), StringComparison.Ordinal)).ToList();
            if (byName.Count == 1) return byName[0];
        }
        return null;
    }

    public ChannelMember? FindMemberByIdentity(string identity) =>
        Members.FirstOrDefault(m => m.Active && m.MatchesIdentity(identity));

    public IReadOnlyList<ChannelMember> ActiveMembers => Members.Where(m => m.Active).ToList();
    public IReadOnlyList<ChannelMember> ActiveAdmins => Members.Where(m => m.Active && m.Roles.HasFlag(ChannelRole.Admin)).ToList();
    public IReadOnlyList<ChannelMember> ActiveDirectors => Members.Where(m => m.Active && m.Roles.HasFlag(ChannelRole.Director)).ToList();
    public IReadOnlyList<ChannelMember> ActiveReporters => Members.Where(m => m.Active && m.Roles.HasFlag(ChannelRole.Reporter)).ToList();
}

/// <summary>지시·보고에 동봉된 첨부파일의 무결성 메타데이터(패킷 JSON에 수납).</summary>
public sealed record ChannelAttachmentMeta(string FileName, long Size, string Sha256)
{
    public static ChannelAttachmentMeta FromFile(string path)
    {
        var info = new FileInfo(path);
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        return new ChannelAttachmentMeta(info.Name, info.Length, hash);
    }
}

public sealed record ChannelDirective(
    string Id,
    string ChannelId,
    string DirectorIdentity,
    string DirectorLoginId,
    string DirectorName,
    string Title,
    string Content,
    DirectivePriority Priority,
    DateTimeOffset? DueAt,
    DirectiveStatus Status,
    SyncState SyncState,
    int Revision,
    IReadOnlyList<string> TargetReporterIdentities,
    IReadOnlyList<ChannelAttachmentMeta> Attachments,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public bool TargetsReporter(ChannelMember member) =>
        TargetReporterIdentities.Count == 0 ||
        TargetReporterIdentities.Any(id => id == "*" || member.MatchesIdentity(id));
}

public sealed record ChannelReport(
    string Id,
    string DirectiveId,
    string ChannelId,
    string ReporterIdentity,
    string ReporterLoginId,
    string ReporterName,
    string ReporterTitle,
    string ReporterOrg,
    ReportStatus Status,
    string ResultText,
    string ReviewComment,
    SyncState SyncState,
    int Revision,
    IReadOnlyList<ChannelAttachmentMeta> Attachments,
    DateTimeOffset? ReadAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? ReviewedAt,
    DateTimeOffset UpdatedAt)
{
    public static string BuildId(string directiveId, string reporterIdentity) => $"{directiveId}:{reporterIdentity}";

    public bool IsCompleted => Status is ReportStatus.Submitted or ReportStatus.Approved;

    public bool IsOverdue(ChannelDirective directive, DateTimeOffset now) =>
        directive.Status == DirectiveStatus.Open &&
        directive.DueAt is { } due &&
        now > due &&
        !IsCompleted;
}

public sealed record ChannelAttachmentRecord(
    long Id,
    string OwnerType,
    string OwnerId,
    string ChannelId,
    string FileName,
    long ExpectedSize,
    string ExpectedSha256,
    long? NoteAttachmentId,
    bool Stored);
