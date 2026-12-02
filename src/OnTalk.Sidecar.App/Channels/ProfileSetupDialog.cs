using System.Windows;
using System.Windows.Controls;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 내 온톡 조직도 표시 정보(이름·직급·소속) 설정 대화상자.
/// 관리자가 온톡 조직도로 초대한 참여자 정보와 본인 계정을 정확히 매칭하기 위해 사용한다.
/// </summary>
public sealed class ProfileSetupDialog : Window
{
    private readonly TextBox _nameBox = new();
    private readonly TextBox _titleBox = new();
    private readonly TextBox _orgBox = new();
    private readonly ListBox _orgCandidates = new() { Height = 120 };
    private readonly List<ContactPerson> _candidates;

    public string UserName => _nameBox.Text.Trim();
    public string UserTitle => _titleBox.Text.Trim();
    public IReadOnlyList<string> UserOrganization => _orgBox.Text
        .Split(['/', '·', '>', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    public ProfileSetupDialog(ChannelUserProfile current, IReadOnlyList<ContactPerson> orgCandidates)
    {
        _candidates = orgCandidates.ToList();
        Title = "내 프로필 설정 · 스페셜 채널";
        Width = 460;
        Height = 460;
        MinWidth = 400;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource("AppWindow");

        _nameBox.Text = current.Name;
        _titleBox.Text = current.Title;
        _orgBox.Text = string.Join(" · ", current.Organization);

        var root = new DockPanel();
        var header = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("Surface"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 14, 18, 14),
        };
        var hStack = new StackPanel();
        hStack.Children.Add(new TextBlock { Text = "내 조직도 표시 정보", Style = (Style)FindResource("PageTitle") });
        hStack.Children.Add(new TextBlock
        {
            Text = $"계정 '{current.LoginId}'에 연결할 이름·직급·소속을 확인하세요. 온톡 조직도 정보와 같아야 초대된 채널 역할이 자동 연결됩니다.",
            Style = (Style)FindResource("Small"),
            Margin = new Thickness(0, 4, 0, 0),
        });
        header.Child = hStack;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("Surface"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 10, 18, 10),
        };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "취소", MinWidth = 76, IsCancel = true };
        var save = new Button { Content = "저장", Style = (Style)FindResource("PrimaryButton"), MinWidth = 84, Margin = new Thickness(8, 0, 0, 0), IsDefault = true };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_nameBox.Text))
            {
                Dialogs.Show(this, "이름을 입력해 주세요.", "프로필 설정", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DialogResult = true;
        };
        btnRow.Children.Add(cancel);
        btnRow.Children.Add(save);
        footer.Child = btnRow;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        body.Children.Add(new TextBlock { Text = "이름", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 3) });
        _nameBox.Tag = "예: 홍길동";
        body.Children.Add(_nameBox);

        body.Children.Add(new TextBlock { Text = "직급", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 8, 0, 3) });
        _titleBox.Tag = "예: 주무관, 팀장";
        body.Children.Add(_titleBox);

        body.Children.Add(new TextBlock { Text = "소속 (상위·하위 부서는 · 또는 / 로 구분)", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 8, 0, 3) });
        _orgBox.Tag = "예: 총무과 · 서무팀";
        body.Children.Add(_orgBox);

        if (_candidates.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "온톡 조직도에서 관찰된 직원 중에서 선택해 자동 입력",
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 12, 0, 4),
            });
            foreach (var p in _candidates)
            {
                _orgCandidates.Items.Add(new ListBoxItem { Content = $"{p.Name} · {p.Title} ({string.Join(" · ", p.Organization)})", Tag = p });
            }
            _orgCandidates.SelectionChanged += (_, _) =>
            {
                if (_orgCandidates.SelectedItem is ListBoxItem { Tag: ContactPerson p })
                {
                    _nameBox.Text = p.Name;
                    _titleBox.Text = p.Title;
                    _orgBox.Text = string.Join(" · ", p.Organization);
                }
            };
            body.Children.Add(_orgCandidates);
        }

        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }
}
