using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 스페셜 채널 전용 창.
/// 좌측: 참여 중인 멀티 채널 목록(+ 개설자/관리자 전용 새 채널 개설).
/// 우측: 선택한 채널에서 본인이 가진 권한(지시자 · 보고자 · 관리자)에 따른 전용 화면 탭을 동적으로 표시한다.
/// </summary>
public sealed class SpecialChannelWindow : Window
{
    private readonly SpecialChannelCoordinator _coordinator;
    private readonly DirectorView _directorView;
    private readonly ReporterView _reporterView;
    private readonly AdminView _adminView;

    private string? _selectedChannelId;
    private bool _showArchived;
    private CancellationTokenSource? _dispatchCts;

    private readonly Button _profileBtn = new();
    private readonly Button _newChannelBtn = new();
    private readonly TextBox _channelSearch = new() { Tag = "채널 검색..." };
    private readonly CheckBox _archivedCheck = new() { Content = "보관 채널 포함", Margin = new Thickness(0, 6, 0, 8) };
    private readonly StackPanel _channelListPanel = new();
    private readonly TextBlock _channelTitle = new();
    private readonly TextBlock _channelSub = new();
    private readonly StackPanel _roleBadges = new() { Orientation = Orientation.Horizontal };
    private readonly TabControl _roleTabs = new();
    private readonly TextBlock _emptyMainText = new();
    private readonly ScrollViewer _selfLinkViewer = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
    private readonly StackPanel _selfLinkPanel = new() { Margin = new Thickness(8) };
    private readonly ProgressBar _progressBar = new() { Height = 3, Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly TextBlock _statusText = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _cancelDispatchBtn = new() { Content = "전송 중단", Visibility = Visibility.Collapsed };

    public SpecialChannelWindow(SpecialChannelCoordinator coordinator)
    {
        _coordinator = coordinator;
        Title = "스페셜 채널 · onTalk.sAIde";
        Width = 1040;
        Height = 700;
        MinWidth = 820;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Style = (Style)FindResource("AppWindow");

        _directorView = new DirectorView(coordinator, this, SetStatus, RunDispatchAsync);
        _reporterView = new ReporterView(coordinator, this, SetStatus, RunDispatchAsync);
        _adminView = new AdminView(coordinator, this, SetStatus, ReloadAll, RunDispatchAsync);

        BuildLayout();

        _coordinator.DataChanged += OnCoordinatorDataChanged;
        Closed += (_, _) =>
        {
            _coordinator.DataChanged -= OnCoordinatorDataChanged;
            _dispatchCts?.Cancel();
        };

        Loaded += (_, _) =>
        {
            RunRescanAndReload(showIfEmpty: false);
            EnsureProfileHint();
        };
    }

    private void BuildLayout()
    {
        var root = new DockPanel();

        // 상단 남색 헤더
        var header = new Border
        {
            Background = (Brush)FindResource("Navy"),
            Padding = new Thickness(18, 11, 18, 11),
        };
        var hDock = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _profileBtn.Style = (Style)FindResource("SmallButton");
        _profileBtn.Click += (_, _) => OpenProfileSetup();
        rightBtns.Children.Add(_profileBtn);

        var pasteBtn = new Button
        {
            Content = "암호문 붙여넣기",
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = "온톡 쪽지에서 복사한 [SC1:...] 암호문을 직접 붙여넣어 복호화합니다.",
        };
        pasteBtn.Click += (_, _) => OnPastePacket();
        rightBtns.Children.Add(pasteBtn);

        var refreshBtn = new Button
        {
            Content = "쪽지 다시 읽기",
            Style = (Style)FindResource("SmallButton"),
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = "보관된 온톡 쪽지에서 스페셜 채널 데이터를 다시 스캔하고 화면을 새로고침합니다.",
        };
        refreshBtn.Click += (_, _) => RunRescanAndReload(showIfEmpty: true);
        rightBtns.Children.Add(refreshBtn);

        _newChannelBtn.Content = "+ 새 채널 개설";
        _newChannelBtn.Style = (Style)FindResource("PrimaryButton");
        _newChannelBtn.Margin = new Thickness(8, 0, 0, 0);
        _newChannelBtn.Click += async (_, _) => await OpenCreateChannelAsync();
        rightBtns.Children.Add(_newChannelBtn);

        DockPanel.SetDock(rightBtns, Dock.Right);
        hDock.Children.Add(rightBtns);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var logo = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 10, 0),
        };
        var logoTxt = new TextBlock { FontWeight = FontWeights.ExtraBold, FontSize = 13, Foreground = (Brush)FindResource("Navy") };
        logoTxt.Inlines.Add(new System.Windows.Documents.Run("s"));
        logoTxt.Inlines.Add(new System.Windows.Documents.Run("AI") { Foreground = (Brush)FindResource("Accent") });
        logoTxt.Inlines.Add(new System.Windows.Documents.Run("de"));
        logo.Child = logoTxt;
        titleStack.Children.Add(logo);
        titleStack.Children.Add(new TextBlock
        {
            Text = "스페셜 채널  ·  온톡 쪽지 암호화 협업",
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
        });
        hDock.Children.Add(titleStack);
        header.Child = hDock;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // 하단 상태·진행률 바
        var footer = new Border
        {
            Background = (Brush)FindResource("Surface"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 7, 16, 7),
        };
        var fStack = new StackPanel();
        fStack.Children.Add(_progressBar);
        var fDock = new DockPanel();
        _cancelDispatchBtn.Style = (Style)FindResource("DangerButton");
        _cancelDispatchBtn.Click += (_, _) => _dispatchCts?.Cancel();
        DockPanel.SetDock(_cancelDispatchBtn, Dock.Right);
        fDock.Children.Add(_cancelDispatchBtn);
        _statusText.Style = (Style)FindResource("Small");
        _statusText.Text = "온톡에서 스페셜 채널 쪽지를 열면 자동으로 복호화·반영됩니다.";
        fDock.Children.Add(_statusText);
        fStack.Children.Add(fDock);
        footer.Child = fStack;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // 본문 좌우 분할
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 좌측 채널 사이드바
        var sidebar = new Border
        {
            Background = (Brush)FindResource("Surface"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(12),
        };
        var sideDock = new DockPanel();
        var sideTop = new StackPanel();
        _channelSearch.TextChanged += (_, _) => RebuildChannelList();
        sideTop.Children.Add(_channelSearch);
        _archivedCheck.Click += (_, _) => { _showArchived = _archivedCheck.IsChecked == true; RebuildChannelList(); };
        sideTop.Children.Add(_archivedCheck);
        DockPanel.SetDock(sideTop, Dock.Top);
        sideDock.Children.Add(sideTop);
        sideDock.Children.Add(new ScrollViewer { Content = _channelListPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        sidebar.Child = sideDock;
        Grid.SetColumn(sidebar, 0);
        bodyGrid.Children.Add(sidebar);

        // 우측 작업 영역
        var mainDock = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
        var chHeader = new Border
        {
            Background = (Brush)FindResource("Surface"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var chHeadDock = new DockPanel();
        DockPanel.SetDock(_roleBadges, Dock.Right);
        chHeadDock.Children.Add(_roleBadges);
        var chHeadLeft = new StackPanel();
        _channelTitle.Style = (Style)FindResource("PageTitle");
        _channelSub.Style = (Style)FindResource("Caption");
        _channelSub.Margin = new Thickness(0, 2, 0, 0);
        chHeadLeft.Children.Add(_channelTitle);
        chHeadLeft.Children.Add(_channelSub);
        chHeadDock.Children.Add(chHeadLeft);
        chHeader.Child = chHeadDock;
        DockPanel.SetDock(chHeader, Dock.Top);
        mainDock.Children.Add(chHeader);

        var contentGrid = new Grid();
        _roleTabs.Style = (Style)FindResource("PillTabs");
        contentGrid.Children.Add(_roleTabs);

        _emptyMainText.Style = (Style)FindResource("Body");
        _emptyMainText.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyMainText.VerticalAlignment = VerticalAlignment.Center;
        _emptyMainText.TextAlignment = TextAlignment.Center;
        _emptyMainText.Foreground = (Brush)FindResource("Muted");
        contentGrid.Children.Add(_emptyMainText);

        _selfLinkViewer.Content = _selfLinkPanel;
        contentGrid.Children.Add(_selfLinkViewer);

        mainDock.Children.Add(contentGrid);
        Grid.SetColumn(mainDock, 1);
        bodyGrid.Children.Add(mainDock);

        root.Children.Add(bodyGrid);
        Content = root;
    }

    private void OnCoordinatorDataChanged(ChannelIngestResult? ingest)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ingest is { Status: ChannelIngestStatus.Applied })
            {
                // 새 채널 초대·설정 패킷이 들어오면 그 채널로 바로 전환해 기존 채널에 머물러 있지 않게 한다.
                if (!string.IsNullOrWhiteSpace(ingest.ChannelId) &&
                    (_selectedChannelId is null || ingest.PacketType == ChannelPacketType.ChannelSync))
                    _selectedChannelId = ingest.ChannelId;
                SetStatus(ingest.Summary, true);
            }
            ReloadAll();
        });
    }

    private void EnsureProfileHint()
    {
        var me = _coordinator.GetCurrentUserProfile();
        if (!me.IsConfigured)
        {
            SetStatus("오른쪽 위 [내 프로필 설정]에서 온톡 조직도의 이름·직급·소속을 등록해 두면 초대된 채널이 자동 연결됩니다.", true);
        }
    }

    private void OpenProfileSetup()
    {
        var current = _coordinator.GetCurrentUserProfile();
        var dlg = new ProfileSetupDialog(current, _coordinator.GetOrgCandidates()) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _coordinator.SaveCurrentUserProfile(dlg.UserName, dlg.UserTitle, dlg.UserOrganization);
            SetStatus($"내 프로필을 저장했습니다: {dlg.UserName} {dlg.UserTitle}", true);
            ReloadAll();
        }
    }

    /// <summary>조직도 사이드카(PeoplePane)에서 선택한 직원을 스페셜 채널 개설/편집 창으로 바로 넘긴다.</summary>
    public async void AcceptOrganizationPeople(ContactPreparation preparation)
    {
        if (preparation.People.Count == 0) return;
        var me = _coordinator.GetCurrentUserProfile();
        // 예전에는 '현재 선택된 채널'(목록 첫 채널이 자동 선택됨)에 무조건 추가해 새 채널을 열 수 없었다.
        // 관리자 권한이 있는 채널이 있으면 새 채널 개설과 기존 채널 추가 중 사용자가 고르게 한다.
        var adminChannels = _coordinator.Store.GetChannels()
            .Where(c => c.Status == ChannelStatus.Active && ChannelPermissions.IsAdmin(c.FindMember(me)))
            .ToList();

        string? targetId = "";
        if (adminChannels.Count > 0)
        {
            targetId = PickChannelForPeople(adminChannels, preparation.People.Count, _coordinator.CanCreateChannel);
            if (targetId is null) return;
        }

        if (targetId.Length > 0 && adminChannels.FirstOrDefault(c => c.Id == targetId) is { } targetChannel)
        {
            _selectedChannelId = targetChannel.Id;
            ReloadAll();
            var dlg = new ChannelEditDialog(_coordinator, targetChannel, preparation.People) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultChannel is { } updated)
            {
                await RunDispatchAsync((onProgress, ct) =>
                    _coordinator.SaveAndSyncChannelAsync(this, updated, null, onProgress, ct));
                ReloadAll();
            }
            return;
        }

        if (_coordinator.CanCreateChannel)
        {
            await OpenCreateChannelAsync(preparation.People);
        }
        else
        {
            Dialogs.Show(this,
                "선택한 직원을 추가할 관리자 권한 채널이 없거나 채널 개설 권한이 없습니다.\n[관리 → 스페셜 채널 권한]에서 관리자 권한을 확인하세요.",
                "스페셜 채널", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>조직도에서 넘어온 직원을 새 채널로 열지, 관리 중인 어느 채널에 추가할지 고른다. 새 채널이면 "", 취소면 null.</summary>
    private string? PickChannelForPeople(IReadOnlyList<SpecialChannel> adminChannels, int peopleCount, bool canCreate)
    {
        string? picked = null;
        var dlg = new Window
        {
            Title = "스페셜 채널 선택",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 560,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("AppWindow"),
        };
        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = $"선택한 직원 {peopleCount}명을 어디에 넣을까요?",
            Style = (Style)FindResource("SectionTitle"),
        });

        if (canCreate)
        {
            var newBtn = new Button
            {
                Content = "+ 새 채널 개설",
                Style = (Style)FindResource("PrimaryButton"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 4, 0, 12),
            };
            newBtn.Click += (_, _) => { picked = ""; dlg.DialogResult = true; };
            stack.Children.Add(newBtn);
        }

        stack.Children.Add(new TextBlock
        {
            Text = "기존 채널에 참여자로 추가",
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var list = new StackPanel();
        foreach (var ch in adminChannels)
        {
            var btn = new Button
            {
                Content = $"{ch.Name}  (참여자 {ch.ActiveMembers.Count}명)",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 6),
            };
            var id = ch.Id;
            btn.Click += (_, _) => { picked = id; dlg.DialogResult = true; };
            list.Children.Add(btn);
        }
        stack.Children.Add(new ScrollViewer { Content = list, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var cancel = new Button { Content = "취소", MinWidth = 76, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        stack.Children.Add(cancel);
        dlg.Content = stack;
        return dlg.ShowDialog() == true ? picked : null;
    }

    private async Task OpenCreateChannelAsync(IReadOnlyList<ContactPerson>? preloadedOrgPeople = null)
    {
        if (!_coordinator.CanCreateChannel)
        {
            Dialogs.Show(this,
                $"현재 계정({_coordinator.LoginId})은 채널 개설 권한이 없습니다.\n[관리(톱니바퀴) → 스페셜 채널 권한]에서 관리자로 등록하거나 정책을 변경하세요.",
                "채널 개설 권한 필요", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var me = _coordinator.GetCurrentUserProfile();
        if (!me.IsConfigured)
        {
            var setup = new ProfileSetupDialog(me, _coordinator.GetOrgCandidates()) { Owner = this };
            if (setup.ShowDialog() != true) return;
            _coordinator.SaveCurrentUserProfile(setup.UserName, setup.UserTitle, setup.UserOrganization);
        }

        var dlg = new ChannelEditDialog(_coordinator, editing: null, preloadedOrgPeople) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultChannel is not { } created) return;

        await RunDispatchAsync((onProgress, ct) =>
            _coordinator.SaveAndSyncChannelAsync(this, created, null, onProgress, ct));
        _selectedChannelId = created.Id;
        ReloadAll();
    }

    public void ReloadAll()
    {
        var me = _coordinator.GetCurrentUserProfile();
        _profileBtn.Content = me.IsConfigured ? $"내 프로필: {me.Name}" : "내 프로필 설정";
        _newChannelBtn.IsEnabled = _coordinator.CanCreateChannel;
        _newChannelBtn.ToolTip = _coordinator.CanCreateChannel
            ? "새 스페셜 채널을 개설합니다 (개설자는 자동 관리자, 별도 관리자 최대 3명 지정 가능)."
            : "1차 정책상 지정된 관리자만 채널을 개설할 수 있습니다. [관리 → 스페셜 채널 권한]에서 설정하세요.";

        RebuildChannelList();
        RebuildSelectedChannel();
    }

    private void RebuildChannelList()
    {
        _channelListPanel.Children.Clear();
        var me = _coordinator.GetCurrentUserProfile();
        var q = _channelSearch.Text.Trim();
        var channels = _coordinator.Store.GetChannels()
            .Where(c => _showArchived || c.Status == ChannelStatus.Active)
            .Where(c => string.IsNullOrEmpty(q) ||
                        c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        c.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (channels.Count == 0)
        {
            _channelListPanel.Children.Add(new TextBlock
            {
                Text = "참여 중인 스페셜 채널이 없습니다.\n관리자 초대를 받거나 새 채널을 개설하세요.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(4, 16, 4, 0),
            });
            return;
        }

        if (_selectedChannelId is null || channels.All(c => c.Id != _selectedChannelId))
        {
            _selectedChannelId = channels[0].Id;
        }

        foreach (var ch in channels)
        {
            var isSelected = ch.Id == _selectedChannelId;
            var myMember = ch.FindMember(me);
            var badgeCount = _coordinator.Store.CountChannelActionItemsForChannel(ch, me);

            var card = new Border
            {
                Background = (Brush)FindResource(isSelected ? "AccentSoft" : "SurfaceAlt"),
                BorderBrush = (Brush)FindResource(isSelected ? "Accent" : "Line"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            var dock = new DockPanel();
            if (badgeCount > 0)
            {
                var badge = ChannelUiHelpers.Badge(badgeCount.ToString(), "DangerSoft", "Danger");
                DockPanel.SetDock(badge, Dock.Right);
                dock.Children.Add(badge);
            }
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = ch.Status == ChannelStatus.Archived ? $"[보관] {ch.Name}" : ch.Name,
                FontWeight = FontWeights.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = myMember is not null ? myMember.RoleLabel : "프로필 매칭 필요",
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 2, 0, 0),
            });
            dock.Children.Add(stack);
            card.Child = dock;

            var capturedId = ch.Id;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _selectedChannelId = capturedId;
                RebuildChannelList();
                RebuildSelectedChannel();
            };
            _channelListPanel.Children.Add(card);
        }
    }

    private void RebuildSelectedChannel()
    {
        _roleBadges.Children.Clear();
        var prevTabTag = (_roleTabs.SelectedItem as TabItem)?.Tag?.ToString();
        _roleTabs.Items.Clear();

        var ch = _selectedChannelId is not null ? _coordinator.Store.GetChannel(_selectedChannelId) : null;
        _selfLinkViewer.Visibility = Visibility.Collapsed;
        _selfLinkPanel.Children.Clear();
        if (ch is null)
        {
            _channelTitle.Text = "선택된 스페셜 채널 없음";
            _channelSub.Text = "관리자는 [+ 새 채널 개설]로 채널을 만들고, 참여자는 온톡에서 초대 쪽지를 열면 자동으로 표시됩니다.";
            _roleTabs.Visibility = Visibility.Collapsed;
            _emptyMainText.Text =
                "표시할 스페셜 채널이 없습니다.\n\n" +
                "• 관리자: 우측 상단 [+ 새 채널 개설]에서 온톡 조직도로 참여자와 권한을 지정하세요.\n" +
                "• 지시자·보고자: 온톡 받은 쪽지함에서 [스페셜채널 전용 데이터] 쪽지를 클릭해 열거나,\n" +
                "  위 [쪽지 다시 읽기] / [암호문 붙여넣기] 버튼을 눌러 복호화하세요.";
            _emptyMainText.Visibility = Visibility.Visible;
            return;
        }

        var me = _coordinator.GetCurrentUserProfile();
        var myMember = ch.FindMember(me);
        _channelTitle.Text = ch.Name;
        _channelSub.Text = $"{(string.IsNullOrWhiteSpace(ch.Description) ? "설명 없음" : ch.Description)}  ·  개설자: {ch.CreatorName}  ·  참여자 {ch.ActiveMembers.Count}명";

        if (myMember is null)
        {
            _roleTabs.Visibility = Visibility.Collapsed;
            _emptyMainText.Visibility = Visibility.Collapsed;
            _selfLinkViewer.Visibility = Visibility.Visible;

            var card = new Border { Style = (Style)FindResource("Card"), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = "이 채널에서 본인 이름을 선택해 연결하세요", Style = (Style)FindResource("SectionTitle") });
            stack.Children.Add(new TextBlock
            {
                Text = "채널 데이터가 정상적으로 수신되었습니다. 아래 참여자 목록에서 본인을 한 번 클릭하면 내 프로필이 자동 연결되고 역할 화면(보고자·지시자·관리자)이 즉시 열립니다.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(0, 0, 0, 12),
            });

            foreach (var member in ch.ActiveMembers)
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var pickBtn = new Button { Content = "본인 연결", Style = (Style)FindResource("PrimaryButton") };
                var captured = member;
                pickBtn.Click += (_, _) =>
                {
                    _coordinator.SaveCurrentUserProfile(captured.Name, captured.Title, captured.Organization);
                    SetStatus($"본인 프로필을 ‘{captured.Name} ({captured.RoleLabel})’에 연결했습니다.", true);
                    ReloadAll();
                };
                DockPanel.SetDock(pickBtn, Dock.Right);
                row.Children.Add(pickBtn);
                row.Children.Add(new TextBlock
                {
                    Text = $"{member.Name}{(string.IsNullOrWhiteSpace(member.Title) ? "" : " · " + member.Title)}  [{member.RoleLabel}]" +
                           (member.OrgLabel.Length > 0 ? $"\n{member.OrgLabel}" : ""),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                stack.Children.Add(row);
            }
            card.Child = stack;
            _selfLinkPanel.Children.Add(card);
            return;
        }

        if (ChannelPermissions.IsAdmin(myMember))
            _roleBadges.Children.Add(ChannelUiHelpers.Badge(myMember.IsCreator ? "개설자(관리자)" : "관리자", "AccentSoft", "AccentText"));
        if (ChannelPermissions.IsDirector(myMember))
            _roleBadges.Children.Add(ChannelUiHelpers.Badge("지시자", "SuccessSoft", "Success"));
        if (ChannelPermissions.IsReporter(myMember))
            _roleBadges.Children.Add(ChannelUiHelpers.Badge("보고자", "WarnSoft", "Warn"));

        _emptyMainText.Visibility = Visibility.Collapsed;
        _roleTabs.Visibility = Visibility.Visible;

        if (ChannelPermissions.IsDirector(myMember))
        {
            _directorView.Bind(ch);
            _roleTabs.Items.Add(new TabItem { Header = "지시자 화면", Tag = "Director", Content = _directorView });
        }
        if (ChannelPermissions.IsReporter(myMember))
        {
            _reporterView.Bind(ch);
            _roleTabs.Items.Add(new TabItem { Header = "보고자 화면", Tag = "Reporter", Content = _reporterView });
        }
        if (ChannelPermissions.IsAdmin(myMember))
        {
            _adminView.Bind(ch);
            _roleTabs.Items.Add(new TabItem { Header = "관리자 · 집계 화면", Tag = "Admin", Content = _adminView });
        }

        if (_roleTabs.Items.Count > 0)
        {
            var match = _roleTabs.Items.OfType<TabItem>().FirstOrDefault(t => t.Tag?.ToString() == prevTabTag);
            _roleTabs.SelectedItem = match ?? _roleTabs.Items[0];
        }
    }

    private async Task RunDispatchAsync(Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>> action)
    {
        if (_dispatchCts is not null)
        {
            SetStatus("이미 다른 온톡 쪽지 발송이 진행 중입니다.", false);
            return;
        }
        _dispatchCts = new CancellationTokenSource();
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.Value = 0;
        _cancelDispatchBtn.Visibility = Visibility.Visible;
        IsEnabled = true;

        try
        {
            var result = await action((step, total, msg) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _progressBar.Value = total > 0 ? Math.Clamp((double)step / total, 0, 1) : 0.5;
                    _statusText.Text = msg;
                    _statusText.Foreground = (Brush)FindResource("AccentText");
                });
            }, _dispatchCts.Token);

            SetStatus(result.Message, result.Succeeded);
        }
        catch (Exception ex)
        {
            SetStatus("발송 처리 중 오류가 발생했습니다: " + ex.Message, false);
        }
        finally
        {
            _dispatchCts.Dispose();
            _dispatchCts = null;
            _progressBar.Visibility = Visibility.Collapsed;
            _cancelDispatchBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void RunRescanAndReload(bool showIfEmpty)
    {
        var summary = _coordinator.RescanStoredNotes();
        ReloadAll();
        if (summary.AppliedCount > 0)
        {
            SetStatus($"보관 쪽지에서 스페셜 채널 데이터 {summary.AppliedCount}건을 자동 복호화해 반영했습니다.", true);
        }
        else if (summary.RejectedCount > 0)
        {
            SetStatus($"스페셜 채널 쪽지 {summary.RejectedCount}건 복호화/검증 실패: {string.Join(" / ", summary.Errors)}", false);
        }
        else if (showIfEmpty)
        {
            SetStatus(summary.FoundNotes == 0
                ? "보관된 스페셜 채널 쪽지가 없습니다. 온톡에서 받은 쪽지를 한 번 열거나 [암호문 붙여넣기]를 사용하세요."
                : $"보관된 스페셜 채널 쪽지 {summary.FoundNotes}건이 모두 최신 상태로 반영되어 있습니다.", true);
        }
    }

    private void OnPastePacket()
    {
        var initial = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        if (ChannelCrypto.IsSpecialChannelNote(initial))
        {
            var res = _coordinator.IngestManualPacket(initial);
            HandleManualIngestResult(res);
            return;
        }

        var dlg = new Window
        {
            Title = "스페셜 채널 암호문 붙여넣기",
            Width = 520,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("AppWindow"),
        };
        var dock = new DockPanel { Margin = new Thickness(16) };
        var top = new TextBlock
        {
            Text = "온톡에서 받은 [스페셜채널 전용 데이터] 쪽지 본문 전체를 복사해 아래에 붙여넣으세요.",
            Style = (Style)FindResource("Small"),
            Margin = new Thickness(0, 0, 0, 8),
        };
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);

        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = initial,
        };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "취소", MinWidth = 76, IsCancel = true };
        var ok = new Button { Content = "복호화 및 반영", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(8, 0, 0, 0), IsDefault = true };
        ok.Click += (_, _) => dlg.DialogResult = true;
        btnRow.Children.Add(cancel);
        btnRow.Children.Add(ok);
        DockPanel.SetDock(btnRow, Dock.Bottom);
        dock.Children.Add(btnRow);
        dock.Children.Add(box);
        dlg.Content = dock;

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(box.Text))
        {
            HandleManualIngestResult(_coordinator.IngestManualPacket(box.Text));
        }
    }

    private void HandleManualIngestResult(ChannelIngestResult res)
    {
        ReloadAll();
        switch (res.Status)
        {
            case ChannelIngestStatus.Applied:
                if (!string.IsNullOrWhiteSpace(res.ChannelId)) _selectedChannelId = res.ChannelId;
                ReloadAll();
                SetStatus(res.Summary, true);
                break;
            case ChannelIngestStatus.DuplicateIgnored:
                SetStatus("이미 반영된 스페셜 채널 데이터입니다.", true);
                break;
            case ChannelIngestStatus.StaleRevisionIgnored:
                SetStatus("더 최신 데이터가 이미 반영되어 있습니다.", true);
                break;
            case ChannelIngestStatus.NotSpecialChannel:
                SetStatus("스페셜 채널 암호문([SC1:...]) 형식이 아닙니다. 쪽지 본문 전체를 복사해 주세요.", false);
                break;
            default:
                SetStatus($"복호화 실패: {res.Error}", false);
                break;
        }
    }

    private void SetStatus(string message, bool ok)
    {
        _statusText.Text = message;
        _statusText.Foreground = (Brush)FindResource(ok ? "AccentText" : "Danger");
    }
}
