using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 지시자 전용 화면.
/// 내가 발행한 지시 목록을 확인하고, 보고자별 처리 상태·결과 텍스트·첨부파일을 검토(확인완료 / 보완요청 / 미보고자 재전송)한다.
/// </summary>
public sealed class DirectorView : UserControl
{
    private readonly SpecialChannelCoordinator _coordinator;
    private readonly Window _owner;
    private readonly Action<string, bool> _setStatus;
    private readonly Func<Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>>, Task> _runDispatch;

    private SpecialChannel? _channel;
    private string? _selectedDirectiveId;
    private string? _selectedReporterIdentity;
    private string _statusFilter = "All";

    private readonly ComboBox _filterBox = new() { Width = 120 };
    private readonly StackPanel _directiveList = new();
    private readonly StackPanel _detailPanel = new();

    public DirectorView(
        SpecialChannelCoordinator coordinator,
        Window owner,
        Action<string, bool> setStatus,
        Func<Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>>, Task> runDispatch)
    {
        _coordinator = coordinator;
        _owner = owner;
        _setStatus = setStatus;
        _runDispatch = runDispatch;

        BuildLayout();
    }

    private void BuildLayout()
    {
        var root = new DockPanel();

        // 상단 툴바
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var newBtn = new Button
        {
            Content = "+ 새 지시 등록",
            Style = (Style)FindResource("PrimaryButton"),
        };
        newBtn.Click += async (_, _) => await OnNewDirectiveAsync();
        DockPanel.SetDock(newBtn, Dock.Right);
        topBar.Children.Add(newBtn);

        _filterBox.Items.Add(new ComboBoxItem { Content = "전체 지시", Tag = "All" });
        _filterBox.Items.Add(new ComboBoxItem { Content = "진행중", Tag = "Open" });
        _filterBox.Items.Add(new ComboBoxItem { Content = "마감", Tag = "Closed" });
        _filterBox.SelectedIndex = 0;
        _filterBox.SelectionChanged += (_, _) =>
        {
            _statusFilter = (_filterBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
            Refresh();
        };
        var leftTop = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTop.Children.Add(new TextBlock { Text = "지시한 내역", Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        leftTop.Children.Add(_filterBox);
        topBar.Children.Add(leftTop);
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        // 좌우 분할
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftScroll = new ScrollViewer { Content = _directiveList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var rightScroll = new ScrollViewer { Content = _detailPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        Grid.SetColumn(leftScroll, 0);
        Grid.SetColumn(rightScroll, 2);
        grid.Children.Add(leftScroll);
        grid.Children.Add(rightScroll);

        root.Children.Add(grid);
        Content = root;
    }

    public void Bind(SpecialChannel channel)
    {
        if (_channel?.Id != channel.Id)
        {
            _selectedDirectiveId = null;
            _selectedReporterIdentity = null;
        }
        _channel = channel;
        Refresh();
    }

    public void Refresh()
    {
        _directiveList.Children.Clear();
        _detailPanel.Children.Clear();
        if (_channel is null) return;

        var me = _coordinator.GetCurrentUserProfile();
        var myMember = _channel.FindMember(me);
        var allDirectives = _coordinator.Store.GetDirectives(_channel.Id);
        // 지시자는 본인이 발행한 지시(관리자 겸직 시 채널 전체 지시)를 확인한다.
        var mine = allDirectives
            .Where(d => ChannelPermissions.IsAdmin(myMember) ||
                        (myMember is not null && myMember.MatchesIdentity(d.DirectorIdentity)) ||
                        string.Equals(d.DirectorLoginId, me.LoginId, StringComparison.OrdinalIgnoreCase))
            .Where(d => _statusFilter == "All" ||
                        (_statusFilter == "Open" && d.Status == DirectiveStatus.Open) ||
                        (_statusFilter == "Closed" && d.Status == DirectiveStatus.Closed))
            .ToList();

        if (mine.Count == 0)
        {
            _directiveList.Children.Add(new TextBlock
            {
                Text = "표시할 지시가 없습니다.\n우측 상단 [+ 새 지시 등록]으로 지시를 발행하세요.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(4, 12, 4, 0),
            });
            _detailPanel.Children.Add(new TextBlock
            {
                Text = "왼쪽에서 지시를 선택하면 보고자별 처리 결과를 확인할 수 있습니다.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(8, 24, 8, 0),
            });
            return;
        }

        if (_selectedDirectiveId is null || mine.All(d => d.Id != _selectedDirectiveId))
        {
            _selectedDirectiveId = mine[0].Id;
            _selectedReporterIdentity = null;
        }

        var reports = _coordinator.Store.GetReports(_channel.Id);
        foreach (var d in mine)
        {
            var targets = _channel.ActiveReporters.Where(d.TargetsReporter).ToList();
            var dReports = reports.Where(r => r.DirectiveId == d.Id).ToList();
            var completed = dReports.Count(r => r.IsCompleted);
            var isSelected = d.Id == _selectedDirectiveId;

            var card = new Border
            {
                Background = (Brush)FindResource(isSelected ? "AccentSoft" : "Surface"),
                BorderBrush = (Brush)FindResource(isSelected ? "Accent" : "Line"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            var stack = new StackPanel();
            var badges = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 5) };
            badges.Children.Add(ChannelUiHelpers.DirectiveStatusBadge(d.Status));
            if (d.Priority == DirectivePriority.Urgent)
                badges.Children.Add(ChannelUiHelpers.Badge("긴급", "DangerSoft", "Danger"));
            if (d.SyncState == SyncState.PendingSend)
                badges.Children.Add(ChannelUiHelpers.Badge("발송대기", "WarnSoft", "Warn"));
            stack.Children.Add(badges);

            stack.Children.Add(new TextBlock { Text = d.Title, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock
            {
                Text = $"진행: {completed}/{targets.Count}명 완료" +
                       (d.DueAt is { } due ? $" · 기한 {due.ToLocalTime():MM-dd}" : ""),
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 4, 0, 0),
            });

            card.Child = stack;
            var capturedId = d.Id;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _selectedDirectiveId = capturedId;
                _selectedReporterIdentity = null;
                Refresh();
            };
            _directiveList.Children.Add(card);
        }

        var selected = mine.First(d => d.Id == _selectedDirectiveId);
        RenderDirectiveDetail(selected, reports.Where(r => r.DirectiveId == selected.Id).ToList());
    }

    private void RenderDirectiveDetail(ChannelDirective directive, List<ChannelReport> dReports)
    {
        if (_channel is null) return;
        var targets = _channel.ActiveReporters.Where(directive.TargetsReporter).ToList();
        var reportByReporter = dReports.ToDictionary(r => r.ReporterIdentity, StringComparer.OrdinalIgnoreCase);

        // 지시 상세 카드
        var dirCard = new Border { Style = (Style)FindResource("Card") };
        var dStack = new StackPanel();
        var headDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };

        var resendMissing = new Button
        {
            Content = "미보고자 재전송",
            Style = (Style)FindResource("SmallButton"),
            ToolTip = "아직 보고 완료하지 않은 보고자에게 이 지시 패킷을 다시 보냅니다.",
        };
        resendMissing.Click += async (_, _) => await OnResendMissingAsync(directive, targets, reportByReporter);
        actions.Children.Add(resendMissing);

        if (directive.Status == DirectiveStatus.Open)
        {
            var closeBtn = new Button
            {
                Content = "지시 마감",
                Style = (Style)FindResource("SmallButton"),
                Margin = new Thickness(6, 0, 0, 0),
            };
            closeBtn.Click += async (_, _) => await OnCloseDirectiveAsync(directive);
            actions.Children.Add(closeBtn);
        }

        DockPanel.SetDock(actions, Dock.Right);
        headDock.Children.Add(actions);
        headDock.Children.Add(new TextBlock { Text = directive.Title, Style = (Style)FindResource("PageTitle"), TextWrapping = TextWrapping.Wrap });
        dStack.Children.Add(headDock);

        dStack.Children.Add(new TextBlock
        {
            Text = $"지시자: {directive.DirectorName} · 발행: {directive.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · " +
                   $"기한: {(directive.DueAt is { } du ? du.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "없음")} · " +
                   $"상태: {directive.Status.ToKorean()}",
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 0, 0, 8),
        });
        dStack.Children.Add(new TextBlock { Text = directive.Content, Style = (Style)FindResource("Body") });

        if (directive.Attachments.Count > 0)
        {
            dStack.Children.Add(new TextBlock { Text = "지시 첨부파일", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 10, 0, 3) });
            dStack.Children.Add(ChannelUiHelpers.BuildAttachmentViewer(_owner, _coordinator.Store, "Directive", directive.Id, Refresh));
        }

        dirCard.Child = dStack;
        _detailPanel.Children.Add(dirCard);

        // 보고자별 처리 결과 카드
        var rptCard = new Border { Style = (Style)FindResource("Card") };
        var rStack = new StackPanel();
        var completedCount = targets.Count(t => reportByReporter.TryGetValue(t.DisplayIdentity, out var r) && r.IsCompleted);
        rStack.Children.Add(new TextBlock
        {
            Text = $"보고자별 처리 결과 ({completedCount} / {targets.Count}명 보고 완료)",
            Style = (Style)FindResource("SectionTitle"),
        });

        if (targets.Count == 0)
        {
            rStack.Children.Add(new TextBlock { Text = "대상 보고자가 없습니다.", Style = (Style)FindResource("Small") });
        }
        else
        {
            foreach (var t in targets)
            {
                reportByReporter.TryGetValue(t.DisplayIdentity, out var r);
                var status = r?.Status ?? ReportStatus.Unread;
                var isPicked = string.Equals(_selectedReporterIdentity, t.DisplayIdentity, StringComparison.OrdinalIgnoreCase);

                var rowBorder = new Border
                {
                    Background = (Brush)FindResource(isPicked ? "AccentSoft" : "SurfaceAlt"),
                    BorderBrush = (Brush)FindResource(isPicked ? "Accent" : "Line"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6),
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                var rowDock = new DockPanel();
                var badge = ChannelUiHelpers.ReportStatusBadge(status);
                DockPanel.SetDock(badge, Dock.Right);
                rowDock.Children.Add(badge);

                var info = new StackPanel();
                info.Children.Add(new TextBlock
                {
                    Text = $"{t.Name} · {t.Title}" + (t.OrgLabel.Length > 0 ? $" ({t.OrgLabel})" : ""),
                    FontWeight = FontWeights.SemiBold,
                });
                var preview = r is null
                    ? "아직 보고가 접수되지 않았습니다."
                    : $"{(string.IsNullOrWhiteSpace(r.ResultText) ? "(결과 내용 없음)" : r.ResultText.ReplaceLineEndings(" "))}" +
                      (r.Attachments.Count > 0 ? $" · 첨부 {r.Attachments.Count}개" : "");
                info.Children.Add(new TextBlock
                {
                    Text = preview,
                    Style = (Style)FindResource("Caption"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
                rowDock.Children.Add(info);
                rowBorder.Child = rowDock;

                var capturedId = t.DisplayIdentity;
                rowBorder.MouseLeftButtonUp += (_, _) =>
                {
                    _selectedReporterIdentity = capturedId;
                    Refresh();
                };
                rStack.Children.Add(rowBorder);
            }
        }
        rptCard.Child = rStack;
        _detailPanel.Children.Add(rptCard);

        // 선택한 보고자 상세 & 검토(승인/보완요청) 패널
        if (_selectedReporterIdentity is not null &&
            targets.FirstOrDefault(t => string.Equals(t.DisplayIdentity, _selectedReporterIdentity, StringComparison.OrdinalIgnoreCase)) is { } chosenTarget)
        {
            reportByReporter.TryGetValue(chosenTarget.DisplayIdentity, out var chosenReport);
            RenderReportReviewCard(directive, chosenTarget, chosenReport);
        }
    }

    private void RenderReportReviewCard(ChannelDirective directive, ChannelMember reporter, ChannelReport? report)
    {
        if (_channel is null) return;
        var card = new Border { Style = (Style)FindResource("Card") };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"처리 결과 상세 및 검토 · {reporter.Name} ({reporter.OrgLabel})",
            Style = (Style)FindResource("SectionTitle"),
        });

        if (report is null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "아직 제출된 처리 결과가 없습니다. 위 [미보고자 재전송]으로 지시를 다시 보낼 수 있습니다.",
                Style = (Style)FindResource("Small"),
            });
            card.Child = stack;
            _detailPanel.Children.Add(card);
            return;
        }

        stack.Children.Add(new TextBlock
        {
            Text = $"현재 상태: {report.Status.ToKorean()} · 제출 시각: {(report.SubmittedAt is { } s ? s.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "-")}",
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 0, 0, 8),
        });
        stack.Children.Add(new TextBox
        {
            Text = report.ResultText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 70,
            Background = (Brush)FindResource("SurfaceAlt"),
        });

        stack.Children.Add(new TextBlock { Text = "보고 첨부파일", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 10, 0, 3) });
        stack.Children.Add(ChannelUiHelpers.BuildAttachmentViewer(_owner, _coordinator.Store, "Report", report.Id, Refresh));

        stack.Children.Add(new TextBlock { Text = "지시자 확인 / 보완 요청 의견", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 10, 0, 3) });
        var commentBox = new TextBox
        {
            Text = report.ReviewComment,
            Tag = "확인 의견이나 보완 요청 사유를 적으세요.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 56,
        };
        stack.Children.Add(commentBox);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var approveBtn = new Button { Content = "확인 완료 (승인)", Style = (Style)FindResource("PrimaryButton") };
        approveBtn.Click += async (_, _) => await OnSendReviewAsync(directive, report, ReportStatus.Approved, commentBox.Text.Trim());

        var reviseBtn = new Button
        {
            Content = "보완 요청",
            Style = (Style)FindResource("DangerButton"),
            Margin = new Thickness(8, 0, 0, 0),
        };
        reviseBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(commentBox.Text))
            {
                Dialogs.Show(_owner, "보완 요청 시 사유를 입력해 주세요.", "보완 요청", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await OnSendReviewAsync(directive, report, ReportStatus.RevisionRequested, commentBox.Text.Trim());
        };
        btnRow.Children.Add(approveBtn);
        btnRow.Children.Add(reviseBtn);
        stack.Children.Add(btnRow);

        card.Child = stack;
        _detailPanel.Children.Add(card);
    }

    private async Task OnNewDirectiveAsync()
    {
        if (_channel is null) return;
        var dlg = new DirectiveComposeDialog(_channel, _coordinator.GetCurrentUserProfile()) { Owner = _owner };
        if (dlg.ShowDialog() != true || dlg.ResultDirective is not { } directive) return;

        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSendDirectiveAsync(_owner, _channel, directive, dlg.AttachmentPaths, null, onProgress, ct));
        _selectedDirectiveId = directive.Id;
        Refresh();
    }

    private async Task OnResendMissingAsync(
        ChannelDirective directive,
        List<ChannelMember> targets,
        Dictionary<string, ChannelReport> reportByReporter)
    {
        if (_channel is null) return;
        var missing = targets
            .Where(t => !reportByReporter.TryGetValue(t.DisplayIdentity, out var r) || !r.IsCompleted)
            .Select(t => t.DisplayIdentity)
            .ToList();
        if (missing.Count == 0)
        {
            _setStatus("모든 보고자가 이미 보고를 완료했습니다.", true);
            return;
        }
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSendDirectiveAsync(_owner, _channel, directive, [], missing, onProgress, ct));
    }

    private async Task OnCloseDirectiveAsync(ChannelDirective directive)
    {
        if (_channel is null) return;
        var closed = directive with
        {
            Status = DirectiveStatus.Closed,
            Revision = directive.Revision + 1,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSendDirectiveAsync(_owner, _channel, closed, [], null, onProgress, ct));
        Refresh();
    }

    private async Task OnSendReviewAsync(ChannelDirective directive, ChannelReport report, ReportStatus status, string comment)
    {
        if (_channel is null) return;
        var updated = report with
        {
            Status = status,
            ReviewComment = comment,
            Revision = report.Revision + 1,
            ReviewedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSendReviewAsync(_owner, _channel, directive, updated, onProgress, ct));
        Refresh();
    }
}
