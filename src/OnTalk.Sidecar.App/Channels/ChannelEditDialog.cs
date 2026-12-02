using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 스페셜 채널 생성 및 수정 대화상자.
/// - 온톡 조직도 선택 인원 즉시 불러오기 + 조직도 캐시 검색 + 직접 입력 추가 지원.
/// - 개설자는 자동 관리자(해제 불가)이며, 개설자만 별도 관리자를 최대 3명까지 추가 지정할 수 있다.
/// </summary>
public sealed class ChannelEditDialog : Window
{
    private sealed class MemberDraft
    {
        public string DisplayIdentity { get; init; } = "";
        public string LoginId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Title { get; init; } = "";
        public IReadOnlyList<string> Organization { get; init; } = [];
        public bool IsCreator { get; init; }
        public bool IsAdmin { get; set; }
        public bool IsDirector { get; set; }
        public bool IsReporter { get; set; }

        public ChannelRole Roles =>
            (IsAdmin ? ChannelRole.Admin : ChannelRole.None) |
            (IsDirector ? ChannelRole.Director : ChannelRole.None) |
            (IsReporter ? ChannelRole.Reporter : ChannelRole.None);
    }

    private readonly SpecialChannelCoordinator _coordinator;
    private readonly SpecialChannel? _editing;
    private readonly ChannelUserProfile _me;
    private readonly bool _canManageAdditionalAdmins;
    private readonly List<MemberDraft> _members = [];

    private readonly TextBox _nameBox = new() { MaxLength = 60 };
    private readonly TextBox _descBox = new() { MaxLength = 240, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 54 };
    private readonly TextBox _orgSearchBox = new() { Tag = "관찰된 온톡 조직도 직원 이름·부서 검색..." };
    private readonly StackPanel _orgSearchResults = new();
    private readonly TextBox _manualName = new() { Tag = "이름" };
    private readonly TextBox _manualTitle = new() { Tag = "직급" };
    private readonly TextBox _manualOrg = new() { Tag = "소속 (예: 총무과)" };
    private readonly StackPanel _memberListPanel = new();
    private readonly TextBlock _adminQuotaText = new();
    private readonly TextBlock _packetBytesText = new();
    private readonly TextBlock _errorText = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

    public SpecialChannel? ResultChannel { get; private set; }

    public ChannelEditDialog(
        SpecialChannelCoordinator coordinator,
        SpecialChannel? editing = null,
        IReadOnlyList<ContactPerson>? preloadedOrgPeople = null)
    {
        _coordinator = coordinator;
        _editing = editing;
        _me = coordinator.GetCurrentUserProfile();
        _canManageAdditionalAdmins = editing is null || ChannelPermissions.CanManageAdditionalAdmins(editing.FindMember(_me));

        Title = editing is null ? "새 스페셜 채널 개설" : $"스페셜 채널 편집 · {editing.Name}";
        Width = 760;
        Height = 680;
        MinWidth = 660;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource("AppWindow");

        if (editing is not null)
        {
            _nameBox.Text = editing.Name;
            _descBox.Text = editing.Description;
            foreach (var m in editing.Members.Where(x => x.Active))
            {
                _members.Add(new MemberDraft
                {
                    DisplayIdentity = m.DisplayIdentity,
                    LoginId = m.LoginId,
                    Name = m.Name,
                    Title = m.Title,
                    Organization = m.Organization,
                    IsCreator = m.IsCreator,
                    IsAdmin = m.Roles.HasFlag(ChannelRole.Admin),
                    IsDirector = m.Roles.HasFlag(ChannelRole.Director),
                    IsReporter = m.Roles.HasFlag(ChannelRole.Reporter),
                });
            }
        }
        else
        {
            // 개설자는 자동으로 개설자 관리자(IsCreator + Admin)가 된다.
            var creator = _me.ToMember("new", ChannelRole.Admin | ChannelRole.Director, isCreator: true);
            // 프로필은 '주무관', '총무과'처럼 짧게 직접 입력했을 수 있다. 다른 참여자가 보고·회신 쪽지를 보낼 때
            // 온톡 '받는 사람 추가'에서 정확히 찾도록, 관찰된 온톡 조직도에서 본인 항목이 하나로 좁혀지면 그 값으로 기록한다.
            var self = new ContactPerson("me", _me.Name, _me.Title, _me.Organization);
            var observed = coordinator.GetOrgCandidates()
                .Where(p => ChannelProtocol.LooseRecipientMatch(self, new Recipient(p.Name, p.Title, p.Organization)))
                .ToList();
            var exactSelf = observed.Count == 1 ? observed[0] : null;
            _members.Add(new MemberDraft
            {
                DisplayIdentity = exactSelf?.DisplayIdentity ?? creator.DisplayIdentity,
                LoginId = creator.LoginId,
                Name = exactSelf?.Name ?? creator.Name,
                Title = exactSelf?.Title ?? creator.Title,
                Organization = exactSelf?.Organization ?? creator.Organization,
                IsCreator = true,
                IsAdmin = true,
                IsDirector = true,
                IsReporter = false,
            });
        }

        if (preloadedOrgPeople is { Count: > 0 })
        {
            AddOrgPeople(preloadedOrgPeople, ChannelRole.Reporter);
        }

        BuildLayout();
        RefreshOrgSearch();
        RebuildMemberRows();
    }

    private void BuildLayout()
    {
        var root = new DockPanel();

        // Header
        var header = new Border
        {
            Background = (Brush)FindResource("Navy"),
            Padding = new Thickness(18, 12, 18, 12),
        };
        var hStack = new StackPanel();
        hStack.Children.Add(new TextBlock
        {
            Text = _editing is null ? "새 스페셜 채널 개설" : $"채널 설정 및 참여자 관리 · {_editing.Name}",
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 15,
        });
        hStack.Children.Add(new TextBlock
        {
            Text = "온톡 조직도에서 참여자를 지정하고 권한(지시자 · 보고자 · 별도 관리자 최대 3명)을 부여합니다.",
            Foreground = (Brush)FindResource("OnNavyMuted"),
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
        });
        header.Child = hStack;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Footer
        var footer = new Border
        {
            Background = (Brush)FindResource("Surface"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 10, 18, 10),
        };
        var fDock = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button { Content = "취소", MinWidth = 76, IsCancel = true };
        var save = new Button
        {
            Content = _editing is null ? "개설 및 참여자에게 배포" : "변경 저장 및 배포",
            Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(8, 0, 0, 0),
            MinWidth = 150,
            IsDefault = true,
        };
        save.Click += (_, _) => OnConfirm();
        btns.Children.Add(cancel);
        btns.Children.Add(save);
        DockPanel.SetDock(btns, Dock.Right);
        fDock.Children.Add(btns);

        _packetBytesText.Style = (Style)FindResource("Small");
        _packetBytesText.VerticalAlignment = VerticalAlignment.Center;
        fDock.Children.Add(_packetBytesText);
        footer.Child = fDock;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // Main body
        var body = new StackPanel { Margin = new Thickness(16) };

        // 1. 기본 정보 카드
        var infoCard = new Border { Style = (Style)FindResource("Card") };
        var infoStack = new StackPanel();
        infoStack.Children.Add(new TextBlock { Text = "1. 채널 기본 정보", Style = (Style)FindResource("SectionTitle") });
        var infoGrid = new Grid();
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var nameLbl = new TextBlock { Text = "채널명 *", VerticalAlignment = VerticalAlignment.Center };
        _nameBox.Tag = "예: 월간 보안점검 채널";
        _nameBox.TextChanged += (_, _) => UpdatePacketPreview();
        Grid.SetRow(nameLbl, 0); Grid.SetColumn(nameLbl, 0);
        Grid.SetRow(_nameBox, 0); Grid.SetColumn(_nameBox, 1);

        var descLbl = new TextBlock { Text = "설명", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0) };
        _descBox.Margin = new Thickness(0, 8, 0, 0);
        _descBox.Tag = "채널 목적이나 보고 기준을 간단히 적으세요.";
        _descBox.TextChanged += (_, _) => UpdatePacketPreview();
        Grid.SetRow(descLbl, 1); Grid.SetColumn(descLbl, 0);
        Grid.SetRow(_descBox, 1); Grid.SetColumn(_descBox, 1);

        infoGrid.Children.Add(nameLbl); infoGrid.Children.Add(_nameBox);
        infoGrid.Children.Add(descLbl); infoGrid.Children.Add(_descBox);
        infoStack.Children.Add(infoGrid);
        infoCard.Child = infoStack;
        body.Children.Add(infoCard);

        // 2. 온톡 조직도에서 참여자 추가 카드
        var pickerCard = new Border { Style = (Style)FindResource("Card") };
        var pickerStack = new StackPanel();
        var pickerHeader = new DockPanel();
        var importLiveBtn = new Button
        {
            Content = "온톡 조직도 선택 인원 불러오기",
            Style = (Style)FindResource("SmallButton"),
            ToolTip = "지금 온톡 조직도 화면에서 펼쳐/선택한 직원을 참여자 목록에 추가합니다.",
        };
        importLiveBtn.Click += (_, _) => OnImportFromLiveOrg();
        DockPanel.SetDock(importLiveBtn, Dock.Right);
        pickerHeader.Children.Add(importLiveBtn);
        pickerHeader.Children.Add(new TextBlock { Text = "2. 온톡 조직도로 참여자 추가", Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 2, 0, 6) });
        pickerStack.Children.Add(pickerHeader);

        _orgSearchBox.TextChanged += (_, _) => RefreshOrgSearch();
        pickerStack.Children.Add(_orgSearchBox);

        pickerStack.Children.Add(new ScrollViewer
        {
            Content = _orgSearchResults,
            MaxHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 6, 0, 8),
        });

        // 접힌 부서 등 미관찰 인원 직접 입력 보조
        var manualGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        manualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _manualName.Margin = new Thickness(0, 0, 6, 0);
        _manualTitle.Margin = new Thickness(0, 0, 6, 0);
        _manualOrg.Margin = new Thickness(0, 0, 6, 0);
        var addManual = new Button { Content = "직접 추가", Style = (Style)FindResource("SmallButton") };
        addManual.Click += (_, _) => OnAddManualPerson();
        Grid.SetColumn(_manualName, 0);
        Grid.SetColumn(_manualTitle, 1);
        Grid.SetColumn(_manualOrg, 2);
        Grid.SetColumn(addManual, 3);
        manualGrid.Children.Add(_manualName);
        manualGrid.Children.Add(_manualTitle);
        manualGrid.Children.Add(_manualOrg);
        manualGrid.Children.Add(addManual);

        pickerStack.Children.Add(new TextBlock { Text = "조직도에서 아직 보이지 않는 직원 직접 추가", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 2, 0, 2) });
        pickerStack.Children.Add(manualGrid);
        pickerCard.Child = pickerStack;
        body.Children.Add(pickerCard);

        // 3. 참여자 및 역할 지정 카드
        var memberCard = new Border { Style = (Style)FindResource("Card") };
        var memberStack = new StackPanel();
        var mHeader = new DockPanel();
        _adminQuotaText.Style = (Style)FindResource("Small");
        _adminQuotaText.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_adminQuotaText, Dock.Right);
        mHeader.Children.Add(_adminQuotaText);
        mHeader.Children.Add(new TextBlock { Text = "3. 참여자 및 권한 설정", Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 0, 6) });
        memberStack.Children.Add(mHeader);

        memberStack.Children.Add(new TextBlock
        {
            Text = "개설자는 자동으로 관리자가 되며, 개설자는 별도 관리자를 최대 3명까지 추가 지정할 수 있습니다.",
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 0, 0, 8),
        });

        memberStack.Children.Add(_memberListPanel);

        _errorText.Foreground = (Brush)FindResource("Danger");
        _errorText.Margin = new Thickness(0, 8, 0, 0);
        memberStack.Children.Add(_errorText);

        memberCard.Child = memberStack;
        body.Children.Add(memberCard);

        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    private void OnImportFromLiveOrg()
    {
        var live = _coordinator.GetLiveOrgPeople();
        if (live.Count == 0)
        {
            Dialogs.Show(this,
                "현재 온톡 조직도 화면에서 읽힌 직원이 없습니다.\n온톡에서 [조직도] 메뉴를 열고 부서를 펼친 뒤 다시 눌러 주세요.",
                "조직도 불러오기", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var added = AddOrgPeople(live, ChannelRole.Reporter);
        RebuildMemberRows();
        ShowError(added == 0 ? "이미 목록에 있는 직원들입니다." : $"온톡 조직도에서 {added}명을 보고자로 추가했습니다.", isWarningOnly: true);
    }

    private void OnAddManualPerson()
    {
        var name = _manualName.Text.Trim();
        if (name.Length == 0)
        {
            ShowError("추가할 직원의 이름을 입력해 주세요.");
            return;
        }
        var title = _manualTitle.Text.Trim();
        var org = _manualOrg.Text
            .Split(['/', '·', '>', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var person = new ContactPerson("manual:" + Guid.NewGuid().ToString("N"), name, title, org);
        var added = AddOrgPeople([person], ChannelRole.Reporter);
        if (added > 0)
        {
            _manualName.Text = "";
            _manualTitle.Text = "";
            _manualOrg.Text = "";
            RebuildMemberRows();
            HideError();
        }
        else
        {
            ShowError("이름·직급·소속이 같은 참여자가 이미 있습니다.");
        }
    }

    private int AddOrgPeople(IReadOnlyList<ContactPerson> people, ChannelRole defaultRole)
    {
        var added = 0;
        foreach (var p in people)
        {
            if (_members.Any(m => string.Equals(m.DisplayIdentity, p.DisplayIdentity, StringComparison.OrdinalIgnoreCase)))
                continue;
            _members.Add(new MemberDraft
            {
                DisplayIdentity = p.DisplayIdentity,
                LoginId = "",
                Name = p.Name,
                Title = p.Title,
                Organization = p.Organization,
                IsCreator = false,
                IsAdmin = defaultRole.HasFlag(ChannelRole.Admin),
                IsDirector = defaultRole.HasFlag(ChannelRole.Director),
                IsReporter = defaultRole.HasFlag(ChannelRole.Reporter),
            });
            added++;
        }
        return added;
    }

    private void RefreshOrgSearch()
    {
        _orgSearchResults.Children.Clear();
        var query = _orgSearchBox.Text.Trim();
        var candidates = _coordinator.GetOrgCandidates()
            .Where(p => string.IsNullOrEmpty(query) ||
                        p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.Organization.Any(o => o.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Take(20)
            .ToList();

        if (candidates.Count == 0)
        {
            _orgSearchResults.Children.Add(new TextBlock
            {
                Text = "관찰된 조직도 직원이 없습니다. 온톡 조직도에서 부서를 펼치거나 아래 직접 추가를 이용하세요.",
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(2, 4, 2, 4),
            });
            return;
        }

        foreach (var p in candidates)
        {
            var already = _members.Any(m => string.Equals(m.DisplayIdentity, p.DisplayIdentity, StringComparison.OrdinalIgnoreCase));
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var addBtn = new Button
            {
                Content = already ? "추가됨" : "+ 추가",
                Style = (Style)FindResource("SmallButton"),
                IsEnabled = !already,
                MinWidth = 60,
            };
            var captured = p;
            addBtn.Click += (_, _) =>
            {
                AddOrgPeople([captured], ChannelRole.Reporter);
                RefreshOrgSearch();
                RebuildMemberRows();
            };
            DockPanel.SetDock(addBtn, Dock.Right);
            row.Children.Add(addBtn);
            row.Children.Add(new TextBlock
            {
                Text = $"{p.Name} · {p.Title}  ({string.Join(" · ", p.Organization)})",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            _orgSearchResults.Children.Add(row);
        }
    }

    private void RebuildMemberRows()
    {
        _memberListPanel.Children.Clear();
        var additionalAdmins = _members.Count(m => !m.IsCreator && m.IsAdmin);
        _adminQuotaText.Text = $"참여자 {_members.Count}명 · 별도 관리자 {additionalAdmins} / {ChannelPermissions.MaxAdditionalAdmins}명";
        _adminQuotaText.Foreground = additionalAdmins > ChannelPermissions.MaxAdditionalAdmins
            ? (Brush)FindResource("Danger")
            : (Brush)FindResource("AccentText");

        foreach (var m in _members)
        {
            var border = new Border
            {
                Background = (Brush)FindResource(m.IsCreator ? "AccentSoft" : "SurfaceAlt"),
                BorderBrush = (Brush)FindResource("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var dock = new DockPanel();

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var chkDirector = new CheckBox { Content = "지시자", IsChecked = m.IsDirector, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            chkDirector.Click += (_, _) => { m.IsDirector = chkDirector.IsChecked == true; UpdatePacketPreview(); };

            var chkReporter = new CheckBox { Content = "보고자", IsChecked = m.IsReporter, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            chkReporter.Click += (_, _) => { m.IsReporter = chkReporter.IsChecked == true; UpdatePacketPreview(); };

            var chkAdmin = new CheckBox
            {
                Content = m.IsCreator ? "개설자(관리자)" : "관리자",
                IsChecked = m.IsAdmin,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !m.IsCreator && _canManageAdditionalAdmins,
                ToolTip = m.IsCreator
                    ? "채널 개설자는 항상 관리자 권한을 유지합니다."
                    : _canManageAdditionalAdmins
                        ? $"개설자 외 별도 관리자를 최대 {ChannelPermissions.MaxAdditionalAdmins}명까지 지정할 수 있습니다."
                        : "별도 관리자 지정·해제는 채널 개설자만 할 수 있습니다.",
            };
            chkAdmin.Click += (_, _) =>
            {
                if (chkAdmin.IsChecked == true && _members.Count(x => !x.IsCreator && x.IsAdmin) >= ChannelPermissions.MaxAdditionalAdmins)
                {
                    chkAdmin.IsChecked = false;
                    ShowError($"개설자 외 별도 관리자는 최대 {ChannelPermissions.MaxAdditionalAdmins}명까지 지정할 수 있습니다.");
                    return;
                }
                m.IsAdmin = chkAdmin.IsChecked == true;
                HideError();
                RebuildMemberRows();
            };

            right.Children.Add(chkDirector);
            right.Children.Add(chkReporter);
            right.Children.Add(chkAdmin);

            if (!m.IsCreator)
            {
                var delBtn = new Button
                {
                    Content = "제외",
                    Style = (Style)FindResource("SmallButton"),
                    Foreground = (Brush)FindResource("Danger"),
                };
                delBtn.Click += (_, _) =>
                {
                    _members.Remove(m);
                    RefreshOrgSearch();
                    RebuildMemberRows();
                };
                right.Children.Add(delBtn);
            }

            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"{m.Name}{(string.IsNullOrWhiteSpace(m.Title) ? "" : " · " + m.Title)}",
                FontWeight = FontWeights.SemiBold,
            });
            if (m.Organization.Count > 0)
            {
                info.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", m.Organization),
                    Style = (Style)FindResource("Caption"),
                });
            }
            dock.Children.Add(info);
            border.Child = dock;
            _memberListPanel.Children.Add(border);
        }

        UpdatePacketPreview();
    }

    private SpecialChannel BuildCandidateChannel()
    {
        var now = DateTimeOffset.Now;
        var channelId = _editing?.Id ?? Guid.NewGuid().ToString("N");
        var members = _members.Select(m => new ChannelMember(
            channelId, m.DisplayIdentity, m.LoginId, m.Name, m.Title, m.Organization, m.Roles, m.IsCreator, Active: true)).ToList();

        // 기존 참여자 중 제외된 인원이 있으면 키 버전 회전(Key Rotation)으로 제외자 해독 차단
        var keyVersion = _editing?.KeyVersion ?? 1;
        var key = _editing?.Key ?? ChannelCrypto.GenerateChannelKey();
        if (_editing is not null)
        {
            var nextIds = members.Select(m => m.DisplayIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removedAny = _editing.Members.Any(old => old.Active && !nextIds.Contains(old.DisplayIdentity));
            if (removedAny)
            {
                keyVersion++;
                key = ChannelCrypto.GenerateChannelKey();
            }
        }

        var creator = members.FirstOrDefault(m => m.IsCreator);
        return new SpecialChannel(
            channelId,
            _nameBox.Text.Trim(),
            _descBox.Text.Trim(),
            _editing?.Status ?? ChannelStatus.Active,
            (_editing?.Revision ?? 0) + 1,
            keyVersion,
            key,
            _editing?.CreatorLoginId ?? _me.LoginId,
            _editing?.CreatorIdentity ?? creator?.DisplayIdentity ?? _me.DisplayIdentity,
            _editing?.CreatorName ?? creator?.Name ?? _me.Name,
            _editing?.CreatedAt ?? now,
            now,
            members);
    }

    private void UpdatePacketPreview()
    {
        try
        {
            var candidate = BuildCandidateChannel();
            var pkt = ChannelProtocol.BuildChannelSync(
                candidate, _me, DateTimeOffset.Now,
                string.IsNullOrWhiteSpace(_coordinator.Settings.ChannelOrgPassphrase) ? null : _coordinator.Settings.ChannelOrgPassphrase);
            _packetBytesText.Text = $"암호화 배포 패킷 크기: {pkt.ByteCount:N0} / {NoteBytes.Limit:N0} Bytes";
            _packetBytesText.Foreground = pkt.FitsNoteLimit
                ? (Brush)FindResource("Muted")
                : (Brush)FindResource("Danger");
        }
        catch (Exception)
        {
            _packetBytesText.Text = "";
        }
    }

    private void OnConfirm()
    {
        if (string.IsNullOrWhiteSpace(_nameBox.Text))
        {
            ShowError("채널 이름을 입력해 주세요.");
            return;
        }
        var candidate = BuildCandidateChannel();
        var validationError = _editing is null
            ? ChannelPermissions.ValidateMembers(candidate.Members)
            : ChannelPermissions.ValidateMemberChangeAuthorization(_editing.FindMember(_me)!, _editing.Members, candidate.Members);
        if (validationError is not null)
        {
            ShowError(validationError);
            return;
        }

        var pkt = ChannelProtocol.BuildChannelSync(
            candidate, _me, DateTimeOffset.Now,
            string.IsNullOrWhiteSpace(_coordinator.Settings.ChannelOrgPassphrase) ? null : _coordinator.Settings.ChannelOrgPassphrase);
        if (!pkt.FitsNoteLimit)
        {
            ShowError($"배포 패킷 크기({pkt.ByteCount:N0}B)가 온톡 쪽지 한도({NoteBytes.Limit:N0}B)를 넘습니다. 설명이나 참여자 수를 줄여 주세요.");
            return;
        }

        ResultChannel = candidate;
        DialogResult = true;
    }

    private void ShowError(string message, bool isWarningOnly = false)
    {
        _errorText.Text = message;
        _errorText.Foreground = (Brush)FindResource(isWarningOnly ? "AccentText" : "Danger");
        _errorText.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        _errorText.Text = "";
        _errorText.Visibility = Visibility.Collapsed;
    }
}
