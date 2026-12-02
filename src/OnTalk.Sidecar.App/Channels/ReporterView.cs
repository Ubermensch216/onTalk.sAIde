using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 보고자 전용 화면.
/// 지시 받은 내용을 확인한 뒤, 처리상태 + 텍스트 결과 + 첨부파일로 처리 결과를 입력·임시저장·보고 전송한다.
/// </summary>
public sealed class ReporterView : UserControl
{
    private readonly SpecialChannelCoordinator _coordinator;
    private readonly Window _owner;
    private readonly Action<string, bool> _setStatus;
    private readonly Func<Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>>, Task> _runDispatch;

    private SpecialChannel? _channel;
    private string? _selectedDirectiveId;
    private string _filter = "All";

    private readonly ComboBox _filterBox = new() { Width = 140 };
    private readonly StackPanel _directiveList = new();
    private readonly StackPanel _detailPanel = new();
    private readonly List<string> _newAttachmentPaths = [];

    public ReporterView(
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

        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10), VerticalAlignment = VerticalAlignment.Center };
        topBar.Children.Add(new TextBlock { Text = "지시 받은 내역", Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });

        _filterBox.Items.Add(new ComboBoxItem { Content = "전체", Tag = "All" });
        _filterBox.Items.Add(new ComboBoxItem { Content = "미확인 · 미보고", Tag = "Pending" });
        _filterBox.Items.Add(new ComboBoxItem { Content = "보완 요청", Tag = "Revision" });
        _filterBox.Items.Add(new ComboBoxItem { Content = "보고 완료", Tag = "Done" });
        _filterBox.SelectedIndex = 0;
        _filterBox.SelectionChanged += (_, _) =>
        {
            _filter = (_filterBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
            Refresh();
        };
        topBar.Children.Add(_filterBox);
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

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
            _newAttachmentPaths.Clear();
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
        if (myMember is null) return;

        var allDirectives = _coordinator.Store.GetDirectives(_channel.Id)
            .Where(d => d.Status != DirectiveStatus.Draft && d.TargetsReporter(myMember))
            .ToList();
        var myReports = _coordinator.Store.GetReports(_channel.Id)
            .Where(r => myMember.MatchesIdentity(r.ReporterIdentity))
            .ToDictionary(r => r.DirectiveId, StringComparer.OrdinalIgnoreCase);

        var filtered = allDirectives.Where(d =>
        {
            var st = myReports.TryGetValue(d.Id, out var r) ? r.Status : ReportStatus.Unread;
            return _filter switch
            {
                "Pending" => st is ReportStatus.Unread or ReportStatus.Read or ReportStatus.InProgress,
                "Revision" => st == ReportStatus.RevisionRequested,
                "Done" => st is ReportStatus.Submitted or ReportStatus.Approved,
                _ => true,
            };
        }).ToList();

        if (filtered.Count == 0)
        {
            _directiveList.Children.Add(new TextBlock
            {
                Text = "해당 조건의 지시가 없습니다.\n온톡에서 스페셜 채널 지시 쪽지를 열면 자동으로 여기에 등록됩니다.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(4, 12, 4, 0),
            });
            _detailPanel.Children.Add(new TextBlock
            {
                Text = "왼쪽에서 지시를 선택하면 지시 내용을 확인하고 처리 결과를 입력할 수 있습니다.",
                Style = (Style)FindResource("Small"),
                Margin = new Thickness(8, 24, 8, 0),
            });
            return;
        }

        if (_selectedDirectiveId is null || filtered.All(d => d.Id != _selectedDirectiveId))
        {
            _selectedDirectiveId = filtered[0].Id;
            _newAttachmentPaths.Clear();
        }

        foreach (var d in filtered)
        {
            myReports.TryGetValue(d.Id, out var r);
            var st = r?.Status ?? ReportStatus.Unread;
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
            badges.Children.Add(ChannelUiHelpers.ReportStatusBadge(st));
            if (d.Priority == DirectivePriority.Urgent)
                badges.Children.Add(ChannelUiHelpers.Badge("긴급", "DangerSoft", "Danger"));
            if (d.Status == DirectiveStatus.Closed)
                badges.Children.Add(ChannelUiHelpers.Badge("마감", "PageBg", "Muted"));
            stack.Children.Add(badges);

            stack.Children.Add(new TextBlock { Text = d.Title, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock
            {
                Text = $"지시자: {d.DirectorName}" + (d.DueAt is { } due ? $" · 기한 {due.ToLocalTime():MM-dd HH:mm}" : ""),
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 4, 0, 0),
            });

            card.Child = stack;
            var capturedId = d.Id;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _selectedDirectiveId = capturedId;
                _newAttachmentPaths.Clear();
                Refresh();
            };
            _directiveList.Children.Add(card);
        }

        var selected = filtered.First(d => d.Id == _selectedDirectiveId);
        myReports.TryGetValue(selected.Id, out var existingReport);
        RenderReportWorkspace(selected, myMember, existingReport);
    }

    private void RenderReportWorkspace(ChannelDirective directive, ChannelMember myMember, ChannelReport? existing)
    {
        if (_channel is null) return;
        var me = _coordinator.GetCurrentUserProfile();

        // 1. 지시 원문 카드
        var dirCard = new Border { Style = (Style)FindResource("Card") };
        var dStack = new StackPanel();
        dStack.Children.Add(new TextBlock { Text = directive.Title, Style = (Style)FindResource("PageTitle"), TextWrapping = TextWrapping.Wrap });
        dStack.Children.Add(new TextBlock
        {
            Text = $"지시자: {directive.DirectorName} · 발행: {directive.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · " +
                   $"기한: {(directive.DueAt is { } due ? due.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "없음")}",
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(0, 4, 0, 8),
        });
        dStack.Children.Add(new TextBlock { Text = directive.Content, Style = (Style)FindResource("Body") });

        if (directive.Attachments.Count > 0)
        {
            dStack.Children.Add(new TextBlock { Text = "지시 첨부파일", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 10, 0, 3) });
            dStack.Children.Add(ChannelUiHelpers.BuildAttachmentViewer(_owner, _coordinator.Store, "Directive", directive.Id, Refresh));
        }
        dirCard.Child = dStack;
        _detailPanel.Children.Add(dirCard);

        // 보완 요청 또는 승인 피드백 배너
        if (existing is { Status: ReportStatus.RevisionRequested })
        {
            var warn = new Border
            {
                Background = (Brush)FindResource("WarnSoft"),
                BorderBrush = (Brush)FindResource("WarnLine"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 10),
            };
            var wStack = new StackPanel();
            wStack.Children.Add(new TextBlock { Text = "지시자 보완 요청", FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Warn") });
            wStack.Children.Add(new TextBlock { Text = existing.ReviewComment, Style = (Style)FindResource("Body"), Margin = new Thickness(0, 4, 0, 0) });
            warn.Child = wStack;
            _detailPanel.Children.Add(warn);
        }
        else if (existing is { Status: ReportStatus.Approved })
        {
            var ok = new Border
            {
                Background = (Brush)FindResource("SuccessSoft"),
                BorderBrush = (Brush)FindResource("Success"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 10),
            };
            var okStack = new StackPanel();
            okStack.Children.Add(new TextBlock { Text = "지시자 확인 완료", FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("Success") });
            if (!string.IsNullOrWhiteSpace(existing.ReviewComment))
                okStack.Children.Add(new TextBlock { Text = existing.ReviewComment, Style = (Style)FindResource("Body"), Margin = new Thickness(0, 4, 0, 0) });
            ok.Child = okStack;
            _detailPanel.Children.Add(ok);
        }

        // 2. 처리 결과 입력 카드 (처리상태 + 텍스트 결과 + 첨부파일)
        var formCard = new Border { Style = (Style)FindResource("Card") };
        var fStack = new StackPanel();
        fStack.Children.Add(new TextBlock { Text = "처리 결과 입력", Style = (Style)FindResource("SectionTitle") });

        var editable = directive.Status == DirectiveStatus.Open && existing?.Status != ReportStatus.Approved;

        // 처리상태 선택
        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        statusRow.Children.Add(new TextBlock { Text = "처리상태", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), FontWeight = FontWeights.SemiBold });
        var statusCombo = new ComboBox { Width = 160, IsEnabled = editable };
        statusCombo.Items.Add(new ComboBoxItem { Content = "처리중", Tag = ReportStatus.InProgress });
        statusCombo.Items.Add(new ComboBoxItem { Content = "보고완료 (처리 완료)", Tag = ReportStatus.Submitted });
        statusCombo.SelectedIndex = existing?.Status == ReportStatus.InProgress ? 0 : 1;
        statusRow.Children.Add(statusCombo);
        fStack.Children.Add(statusRow);

        // 텍스트 결과 입력
        fStack.Children.Add(new TextBlock { Text = "처리 결과 내용", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 3) });
        var resultBox = new TextBox
        {
            Text = existing?.ResultText ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsReadOnly = !editable,
            Tag = "지시 사항에 대한 처리 결과를 입력하세요.",
        };
        fStack.Children.Add(resultBox);

        var bytesLabel = new TextBlock { Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 4, 0, 8) };
        fStack.Children.Add(bytesLabel);

        // 첨부파일 영역
        var attDock = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var addFileBtn = new Button { Content = "첨부파일 추가…", Style = (Style)FindResource("SmallButton"), IsEnabled = editable };
        DockPanel.SetDock(addFileBtn, Dock.Right);
        attDock.Children.Add(addFileBtn);
        attDock.Children.Add(new TextBlock
        {
            Text = "첨부파일 (온톡 쪽지 첨부: 최대 10개 · 파일당 20MB · exe/lnk 제외)",
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        fStack.Children.Add(attDock);

        var newAttachPanel = new StackPanel();
        fStack.Children.Add(newAttachPanel);

        void RebuildNewAttachments()
        {
            newAttachPanel.Children.Clear();
            foreach (var p in _newAttachmentPaths.ToList())
            {
                var r = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                if (editable)
                {
                    var del = new Button { Content = "제거", Style = (Style)FindResource("SmallButton"), Foreground = (Brush)FindResource("Danger") };
                    del.Click += (_, _) => { _newAttachmentPaths.Remove(p); RebuildNewAttachments(); UpdateBytes(); };
                    DockPanel.SetDock(del, Dock.Right);
                    r.Children.Add(del);
                }
                var info = new FileInfo(p);
                r.Children.Add(new TextBlock { Text = $"[신규 첨부] {info.Name} ({NoteAttachments.Size(info.Length)})", VerticalAlignment = VerticalAlignment.Center });
                newAttachPanel.Children.Add(r);
            }
        }

        if (existing is { Attachments.Count: > 0 })
        {
            fStack.Children.Add(new TextBlock { Text = "기존 제출 첨부파일", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 6, 0, 2) });
            fStack.Children.Add(ChannelUiHelpers.BuildAttachmentViewer(_owner, _coordinator.Store, "Report", existing.Id, Refresh));
        }

        ChannelReport BuildDraft(ReportStatus status, SyncState syncState)
        {
            var now = DateTimeOffset.Now;
            var id = ChannelReport.BuildId(directive.Id, myMember.DisplayIdentity);
            return new ChannelReport(
                id,
                directive.Id,
                _channel.Id,
                myMember.DisplayIdentity,
                me.LoginId,
                myMember.Name,
                myMember.Title,
                myMember.OrgLabel,
                status,
                resultBox.Text.Trim(),
                existing?.ReviewComment ?? "",
                syncState,
                (existing?.Revision ?? 0) + 1,
                existing?.Attachments ?? [],
                existing?.ReadAt ?? now,
                status == ReportStatus.Submitted ? now : existing?.SubmittedAt,
                existing?.ReviewedAt,
                now);
        }

        void UpdateBytes()
        {
            try
            {
                var st = (statusCombo.SelectedItem as ComboBoxItem)?.Tag is ReportStatus rs ? rs : ReportStatus.Submitted;
                var draft = BuildDraft(st, SyncState.PendingSend);
                var pkt = ChannelProtocol.BuildReportSubmit(_channel, draft, me, DateTimeOffset.Now);
                bytesLabel.Text = $"암호화 보고 패킷 크기: {pkt.ByteCount:N0} / {NoteBytes.Limit:N0} Bytes";
                bytesLabel.Foreground = pkt.FitsNoteLimit ? (Brush)FindResource("Muted") : (Brush)FindResource("Danger");
            }
            catch (Exception)
            {
                bytesLabel.Text = "";
            }
        }

        addFileBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "보고 첨부파일 선택", Multiselect = true };
            if (dlg.ShowDialog(_owner) != true) return;
            foreach (var f in dlg.FileNames)
            {
                if (!_newAttachmentPaths.Contains(f, StringComparer.OrdinalIgnoreCase))
                    _newAttachmentPaths.Add(f);
            }
            if (NoteAttachments.Validate(_newAttachmentPaths) is { } err)
            {
                _newAttachmentPaths.RemoveAll(p => dlg.FileNames.Contains(p));
                _setStatus(err, false);
                return;
            }
            RebuildNewAttachments();
            UpdateBytes();
        };

        resultBox.TextChanged += (_, _) => UpdateBytes();
        statusCombo.SelectionChanged += (_, _) => UpdateBytes();
        RebuildNewAttachments();
        UpdateBytes();

        // 하단 버튼
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var saveDraftBtn = new Button { Content = "임시저장", IsEnabled = editable };
        saveDraftBtn.Click += (_, _) =>
        {
            var st = (statusCombo.SelectedItem as ComboBoxItem)?.Tag is ReportStatus rs ? rs : ReportStatus.InProgress;
            var draft = BuildDraft(st, SyncState.LocalDraft) with { Revision = existing?.Revision ?? 0 };
            _coordinator.Store.SaveReport(draft);
            _setStatus("처리 결과 초안을 로컬에 임시저장했습니다.", true);
            Refresh();
        };

        var submitBtn = new Button
        {
            Content = "처리 결과 보고 전송 (암호화 쪽지)",
            Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = editable,
        };
        submitBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(resultBox.Text) && _newAttachmentPaths.Count == 0)
            {
                Dialogs.Show(_owner, "처리 결과 내용이나 첨부파일을 입력해 주세요.", "보고 전송", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var st = (statusCombo.SelectedItem as ComboBoxItem)?.Tag is ReportStatus rs ? rs : ReportStatus.Submitted;
            var report = BuildDraft(st, SyncState.PendingSend);
            await _runDispatch(async (onProgress, ct) =>
                await _coordinator.SaveAndSendReportAsync(_owner, _channel, directive, report, _newAttachmentPaths.ToList(), onProgress, ct));
            _newAttachmentPaths.Clear();
            Refresh();
        };

        actionRow.Children.Add(saveDraftBtn);
        actionRow.Children.Add(submitBtn);
        fStack.Children.Add(actionRow);

        if (!editable)
        {
            fStack.Children.Add(new TextBlock
            {
                Text = existing?.Status == ReportStatus.Approved
                    ? "지시자가 확인 완료한 보고는 수정할 수 없습니다."
                    : "마감된 지시입니다.",
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 8, 0, 0),
            });
        }

        formCard.Child = fStack;
        _detailPanel.Children.Add(formCard);
    }
}
