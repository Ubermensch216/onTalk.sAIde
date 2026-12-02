namespace OnTalk.Sidecar.Core.Channels;

/// <summary>
/// 스페셜 채널 권한 및 제약 검증.
/// - 1차: ChannelCreationPolicy.AdminOnly로 지정된 관리자만 채널 개설 가능(추후 AllUsers 전환 가능).
/// - 채널 개설자는 자동으로 개설자 관리자(IsCreator + Admin)가 되며, 별도 관리자를 최대 3명까지 지정 가능(총 관리자 최대 4명).
/// </summary>
public static class ChannelPermissions
{
    public const int MaxAdditionalAdmins = 3;
    public const int MaxTotalAdmins = 1 + MaxAdditionalAdmins;

    public static bool CanCreateChannel(
        ChannelCreationPolicy policy,
        string? loginId,
        IReadOnlyCollection<string> allowedAdminLoginIds)
    {
        if (string.IsNullOrWhiteSpace(loginId)) return false;
        return policy switch
        {
            ChannelCreationPolicy.AllUsers => true,
            ChannelCreationPolicy.AdminOnly => allowedAdminLoginIds.Any(id =>
                string.Equals(id.Trim(), loginId.Trim(), StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    public static bool IsCreator(ChannelMember? member) =>
        member is { Active: true, IsCreator: true } && member.Roles.HasFlag(ChannelRole.Admin);

    public static bool IsAdmin(ChannelMember? member) =>
        member is { Active: true } && member.Roles.HasFlag(ChannelRole.Admin);

    public static bool IsDirector(ChannelMember? member) =>
        member is { Active: true } && member.Roles.HasFlag(ChannelRole.Director);

    public static bool IsReporter(ChannelMember? member) =>
        member is { Active: true } && member.Roles.HasFlag(ChannelRole.Reporter);

    /// <summary>별도 관리자(최대 3명) 지정·해제는 채널 개설자만 수행할 수 있다.</summary>
    public static bool CanManageAdditionalAdmins(ChannelMember? member) => IsCreator(member);

    public static bool CanDeleteChannel(ChannelMember? member) => IsCreator(member);

    public static bool CanEditChannel(ChannelMember? member) => IsAdmin(member);

    public static bool CanManageMembers(ChannelMember? member) => IsAdmin(member);

    public static bool CanIssueDirective(ChannelMember? member) => IsDirector(member);

    public static bool CanViewAdminDashboard(ChannelMember? member) => IsAdmin(member);

    public static bool CanReviewReport(ChannelMember? member, ChannelDirective directive) =>
        IsAdmin(member) || (IsDirector(member) && member!.MatchesIdentity(directive.DirectorIdentity));

    public static bool CanSubmitReport(ChannelMember? member, ChannelDirective directive) =>
        IsReporter(member) && directive.Status == DirectiveStatus.Open && directive.TargetsReporter(member!);

    public static int CountAdditionalAdmins(IEnumerable<ChannelMember> members) =>
        members.Count(m => m.Active && !m.IsCreator && m.Roles.HasFlag(ChannelRole.Admin));

    /// <summary>채널 참여자 및 역할 구성의 유효성을 검사한다. 문제가 없으면 null.</summary>
    public static string? ValidateMembers(IReadOnlyList<ChannelMember> members)
    {
        var active = members.Where(m => m.Active).ToList();
        if (active.Count == 0)
            return "채널 참여자가 최소 1명 이상 있어야 합니다.";

        var creators = active.Where(m => m.IsCreator).ToList();
        if (creators.Count != 1)
            return "채널에는 개설자(관리자)가 정확히 1명 있어야 합니다.";

        if (!creators[0].Roles.HasFlag(ChannelRole.Admin))
            return "채널 개설자는 반드시 관리자 권한을 유지해야 합니다.";

        var additionalAdmins = active.Count(m => !m.IsCreator && m.Roles.HasFlag(ChannelRole.Admin));
        if (additionalAdmins > MaxAdditionalAdmins)
            return $"개설자 외 별도 관리자는 최대 {MaxAdditionalAdmins}명까지 지정할 수 있습니다 (현재 {additionalAdmins}명).";

        if (active.Any(m => m.Roles == ChannelRole.None))
            return "모든 활성 참여자는 지시자·보고자·관리자 중 하나 이상의 역할을 가져야 합니다.";

        var dup = active.GroupBy(m => m.DisplayIdentity, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
            return $"이름·직급·소속이 같은 중복 참여자가 있습니다 ({dup.First().Name}).";

        return null;
    }

    /// <summary>추가 관리자 변경이 개설자 권한으로 이루어졌는지 확인한다.</summary>
    public static string? ValidateMemberChangeAuthorization(
        ChannelMember actor,
        IReadOnlyList<ChannelMember> previousMembers,
        IReadOnlyList<ChannelMember> nextMembers)
    {
        if (!IsAdmin(actor))
            return "채널 참여자 및 설정 변경은 관리자만 수행할 수 있습니다.";

        var validationError = ValidateMembers(nextMembers);
        if (validationError is not null) return validationError;

        var prevCreator = previousMembers.FirstOrDefault(m => m.Active && m.IsCreator);
        var nextCreator = nextMembers.FirstOrDefault(m => m.Active && m.IsCreator);
        if (prevCreator is not null && nextCreator is not null &&
            !string.Equals(prevCreator.DisplayIdentity, nextCreator.DisplayIdentity, StringComparison.OrdinalIgnoreCase))
        {
            return "채널 개설자는 변경할 수 없습니다.";
        }

        // 추가 관리자 집합이 바뀌었으면 개설자만 허용
        var prevAdmins = previousMembers
            .Where(m => m.Active && !m.IsCreator && m.Roles.HasFlag(ChannelRole.Admin))
            .Select(m => m.DisplayIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nextAdmins = nextMembers
            .Where(m => m.Active && !m.IsCreator && m.Roles.HasFlag(ChannelRole.Admin))
            .Select(m => m.DisplayIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!prevAdmins.SetEquals(nextAdmins) && !CanManageAdditionalAdmins(actor))
            return "별도 관리자 지정 및 해제는 채널 개설자만 할 수 있습니다.";

        return null;
    }
}
