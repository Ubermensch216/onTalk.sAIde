using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core;
using OnTalk.Sidecar.Core.Channels;
using OnTalk.Sidecar.Storage;

namespace OnTalk.Sidecar.App.Channels;

internal static class ChannelUiHelpers
{
    public static Border Badge(string text, string bgKey, string fgKey)
    {
        var app = Application.Current;
        return new Border
        {
            Background = (Brush)app.Resources[bgKey],
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = (Brush)app.Resources[fgKey],
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
            },
        };
    }

    public static Border ReportStatusBadge(ReportStatus status) => status switch
    {
        ReportStatus.Approved => Badge(status.ToKorean(), "SuccessSoft", "Success"),
        ReportStatus.Submitted => Badge(status.ToKorean(), "AccentSoft", "AccentText"),
        ReportStatus.RevisionRequested => Badge(status.ToKorean(), "DangerSoft", "Danger"),
        ReportStatus.InProgress => Badge(status.ToKorean(), "WarnSoft", "Warn"),
        _ => Badge(status.ToKorean(), "PageBg", "Muted"),
    };

    public static Border DirectiveStatusBadge(DirectiveStatus status) => status switch
    {
        DirectiveStatus.Open => Badge(status.ToKorean(), "AccentSoft", "AccentText"),
        DirectiveStatus.Closed => Badge(status.ToKorean(), "SuccessSoft", "Success"),
        DirectiveStatus.Canceled => Badge(status.ToKorean(), "DangerSoft", "Danger"),
        _ => Badge(status.ToKorean(), "PageBg", "Muted"),
    };

    /// <summary>첨부파일 목록과 가져오기(SHA-256 검증)·내보내기 버튼을 렌더링한다.</summary>
    public static UIElement BuildAttachmentViewer(
        Window owner,
        ProfileStore store,
        string ownerType,
        string ownerId,
        Action refresh)
    {
        var list = store.GetChannelAttachments(ownerType, ownerId);
        var panel = new StackPanel();
        if (list.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "첨부파일 없음",
                Style = (Style)Application.Current.Resources["Caption"],
            });
            return panel;
        }

        foreach (var att in list)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal };

            var importBtn = new Button
            {
                Content = att.Stored ? "다시 가져오기" : "가져오기",
                Style = (Style)Application.Current.Resources["SmallButton"],
                ToolTip = "온톡에서 저장한 파일을 선택해 SHA-256 무결성 검증 후 암호화 보관합니다.",
            };
            importBtn.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = $"첨부파일 가져오기 ({att.FileName})",
                    FileName = att.FileName,
                };
                if (dlg.ShowDialog(owner) != true) return;
                try
                {
                    var bytes = File.ReadAllBytes(dlg.FileName);
                    store.StoreChannelAttachment(att.Id, bytes, verifyExpectedHash: true);
                    Dialogs.Show(owner, $"‘{att.FileName}’의 SHA-256 무결성을 확인하고 암호화 보관했습니다.", "첨부파일 보관");
                    refresh();
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
                {
                    Dialogs.Show(owner, $"가져오지 못했습니다.\n{ex.Message}", "첨부파일 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            btns.Children.Add(importBtn);

            var exportBtn = new Button
            {
                Content = "내보내기",
                Style = (Style)Application.Current.Resources["SmallButton"],
                Margin = new Thickness(6, 0, 0, 0),
                IsEnabled = att.Stored,
            };
            exportBtn.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "보관 첨부파일 내보내기",
                    FileName = att.FileName,
                };
                if (dlg.ShowDialog(owner) != true) return;
                try
                {
                    var bytes = store.ReadChannelAttachment(att.Id);
                    File.WriteAllBytes(dlg.FileName, bytes);
                    Dialogs.Show(owner, $"파일을 내보냈습니다:\n{dlg.FileName}", "첨부파일 내보내기");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
                {
                    Dialogs.Show(owner, $"내보내지 못했습니다.\n{ex.Message}", "첨부파일 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            btns.Children.Add(exportBtn);

            DockPanel.SetDock(btns, Dock.Right);
            row.Children.Add(btns);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"{att.FileName} ({NoteAttachments.Size(att.ExpectedSize)})",
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            info.Children.Add(new TextBlock
            {
                Text = att.Stored ? "보관됨 · SHA-256 검증 완료" : "미보관 · 온톡 쪽지에서 저장 후 '가져오기'로 확보",
                Style = (Style)Application.Current.Resources["Caption"],
            });
            row.Children.Add(info);
            panel.Children.Add(row);
        }

        return panel;
    }
}

/// <summary>지시자가 새 지시를 작성·편집하는 대화상자 (제목·내용·우선순위·기한·대상 보고자·첨부파일·실시간 패킷 바이트).</summary>
public sealed class DirectiveComposeDialog : Window
{
    private readonly SpecialChannel _channel;
    private readonly ChannelUserProfile _me;
    private readonly ChannelDirective? _editing;
    private readonly TextBox _titleBox = new() { MaxLength = 80, Tag = "지시 제목을 입력하세요" };
    private readonly TextBox _contentBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ComboBox _priorityBox = new();
    private readonly DatePicker _dueDate = new();
    private readonly List<(ChannelMember Member, CheckBox Check)> _targetChecks = [];
    private readonly List<string> _attachmentPaths = [];
    private readonly StackPanel _attachList = new();
    private readonly TextBlock _bytesText = new();
    private readonly TextBlock _errorText = new() { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };

    public ChannelDirective? ResultDirective { get; private set; }
    public IReadOnlyList<string> AttachmentPaths => _attachmentPaths;

    public DirectiveComposeDialog(SpecialChannel channel, ChannelUserProfile me, ChannelDirective? editing = null)
    {
        _channel = channel;
        _me = me;
        _editing = editing;

        Title = editing is null ? $"새 지시 등록 · {channel.Name}" : $"지시 수정 · {editing.Title}";
        Width = 620;
        Height = 620;
        MinWidth = 520;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Style = (Style)FindResource("AppWindow");

        _priorityBox.Items.Add(new ComboBoxItem { Content = "일반", Tag = DirectivePriority.Normal });
        _priorityBox.Items.Add(new ComboBoxItem { Content = "긴급", Tag = DirectivePriority.Urgent });
        _priorityBox.SelectedIndex = editing?.Priority == DirectivePriority.Urgent ? 1 : 0;

        if (editing is not null)
        {
            _titleBox.Text = editing.Title;
            _contentBox.Text = editing.Content;
            if (editing.DueAt is { } due) _dueDate.SelectedDate = due.ToLocalTime().Date;
        }

        BuildLayout();
        UpdateByteCounter();
    }

    private void BuildLayout()
    {
        var root = new DockPanel();

        var header = new Border { Background = (Brush)FindResource("Navy"), Padding = new Thickness(18, 12, 18, 12) };
        header.Child = new TextBlock
        {
            Text = _editing is null ? $"[{_channel.Name}] 새 지시 작성" : $"[{_channel.Name}] 지시 수정",
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 15,
        };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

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
        var submit = new Button
        {
            Content = _editing is null ? "지시 발행 (쪽지 발송)" : "수정 발행 (쪽지 발송)",
            Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(8, 0, 0, 0),
            MinWidth = 148,
            IsDefault = true,
        };
        submit.Click += (_, _) => OnSubmit();
        btns.Children.Add(cancel);
        btns.Children.Add(submit);
        DockPanel.SetDock(btns, Dock.Right);
        fDock.Children.Add(btns);
        _bytesText.Style = (Style)FindResource("Small");
        _bytesText.VerticalAlignment = VerticalAlignment.Center;
        fDock.Children.Add(_bytesText);
        footer.Child = fDock;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new StackPanel { Margin = new Thickness(16) };

        body.Children.Add(new TextBlock { Text = "지시 제목 *", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 3) });
        _titleBox.TextChanged += (_, _) => UpdateByteCounter();
        body.Children.Add(_titleBox);

        var metaGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var pStack = new StackPanel();
        pStack.Children.Add(new TextBlock { Text = "우선순위", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 3) });
        pStack.Children.Add(_priorityBox);
        var dStack = new StackPanel();
        dStack.Children.Add(new TextBlock { Text = "처리 기한 (선택 · 당일 18:00 기준)", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 0, 0, 3) });
        dStack.Children.Add(_dueDate);
        Grid.SetColumn(pStack, 0);
        Grid.SetColumn(dStack, 2);
        metaGrid.Children.Add(pStack);
        metaGrid.Children.Add(dStack);
        body.Children.Add(metaGrid);

        body.Children.Add(new TextBlock { Text = "지시 내용 *", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 10, 0, 3) });
        _contentBox.TextChanged += (_, _) => UpdateByteCounter();
        body.Children.Add(_contentBox);

        // 대상 보고자 선택
        body.Children.Add(new TextBlock { Text = "대상 보고자", Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 12, 0, 4) });
        var reporters = _channel.ActiveReporters;
        if (reporters.Count == 0)
        {
            body.Children.Add(new TextBlock { Text = "채널에 지정된 보고자가 없습니다. 관리자가 보고자를 먼저 추가해야 합니다.", Foreground = (Brush)FindResource("Warn") });
        }
        else
        {
            var wrap = new WrapPanel();
            foreach (var r in reporters)
            {
                var isChecked = _editing is null || _editing.TargetsReporter(r);
                var chk = new CheckBox
                {
                    Content = $"{r.Name}({r.Title})",
                    IsChecked = isChecked,
                    Margin = new Thickness(0, 2, 14, 4),
                };
                chk.Click += (_, _) => UpdateByteCounter();
                _targetChecks.Add((r, chk));
                wrap.Children.Add(chk);
            }
            body.Children.Add(wrap);
        }

        // 첨부파일
        var attHeader = new DockPanel { Margin = new Thickness(0, 12, 0, 4) };
        var addFile = new Button { Content = "첨부파일 추가…", Style = (Style)FindResource("SmallButton") };
        addFile.Click += (_, _) => OnAddAttachment();
        DockPanel.SetDock(addFile, Dock.Right);
        attHeader.Children.Add(addFile);
        attHeader.Children.Add(new TextBlock
        {
            Text = "첨부파일 (최대 10개 · 파일당 20MB · exe/lnk 제외)",
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        body.Children.Add(attHeader);
        body.Children.Add(_attachList);

        _errorText.Foreground = (Brush)FindResource("Danger");
        _errorText.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(_errorText);

        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    private void OnAddAttachment()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "지시 첨부파일 선택", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames)
        {
            if (!_attachmentPaths.Contains(f, StringComparer.OrdinalIgnoreCase))
                _attachmentPaths.Add(f);
        }
        var err = NoteAttachments.Validate(_attachmentPaths);
        if (err is not null)
        {
            _attachmentPaths.RemoveAll(p => dlg.FileNames.Contains(p));
            ShowError(err);
            return;
        }
        RebuildAttachments();
        UpdateByteCounter();
    }

    private void RebuildAttachments()
    {
        _attachList.Children.Clear();
        foreach (var path in _attachmentPaths.ToList())
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var del = new Button { Content = "삭제", Style = (Style)FindResource("SmallButton"), Foreground = (Brush)FindResource("Danger") };
            del.Click += (_, _) => { _attachmentPaths.Remove(path); RebuildAttachments(); UpdateByteCounter(); };
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);
            var info = new FileInfo(path);
            row.Children.Add(new TextBlock { Text = $"{info.Name} ({NoteAttachments.Size(info.Length)})", VerticalAlignment = VerticalAlignment.Center });
            _attachList.Children.Add(row);
        }
    }

    private ChannelDirective BuildCandidate()
    {
        var now = DateTimeOffset.Now;
        var priority = (_priorityBox.SelectedItem as ComboBoxItem)?.Tag is DirectivePriority p ? p : DirectivePriority.Normal;
        DateTimeOffset? due = _dueDate.SelectedDate is { } d
            ? new DateTimeOffset(d.Year, d.Month, d.Day, 18, 0, 0, KoreanNoteTime.SeoulOffset)
            : null;
        var targets = _targetChecks.Where(t => t.Check.IsChecked == true).Select(t => t.Member.DisplayIdentity).ToList();
        var meMember = _channel.FindMember(_me);
        return new ChannelDirective(
            _editing?.Id ?? Guid.NewGuid().ToString("N"),
            _channel.Id,
            meMember?.DisplayIdentity ?? _me.DisplayIdentity,
            _me.LoginId,
            meMember?.Name ?? _me.Name,
            _titleBox.Text.Trim(),
            _contentBox.Text.Trim(),
            priority,
            due,
            _editing?.Status ?? DirectiveStatus.Open,
            SyncState.PendingSend,
            (_editing?.Revision ?? 0) + 1,
            targets,
            _editing?.Attachments ?? [],
            _editing?.CreatedAt ?? now,
            now);
    }

    private void UpdateByteCounter()
    {
        try
        {
            var candidate = BuildCandidate();
            var pkt = ChannelProtocol.BuildDirectiveUpsert(_channel, candidate, _me, DateTimeOffset.Now);
            _bytesText.Text = $"암호화 패킷 크기: {pkt.ByteCount:N0} / {NoteBytes.Limit:N0} Bytes";
            _bytesText.Foreground = pkt.FitsNoteLimit ? (Brush)FindResource("Muted") : (Brush)FindResource("Danger");
        }
        catch (Exception)
        {
            _bytesText.Text = "";
        }
    }

    private void OnSubmit()
    {
        if (string.IsNullOrWhiteSpace(_titleBox.Text))
        {
            ShowError("지시 제목을 입력해 주세요.");
            return;
        }
        if (string.IsNullOrWhiteSpace(_contentBox.Text))
        {
            ShowError("지시 내용을 입력해 주세요.");
            return;
        }
        if (_targetChecks.Count > 0 && !_targetChecks.Any(t => t.Check.IsChecked == true))
        {
            ShowError("대상 보고자를 1명 이상 선택해 주세요.");
            return;
        }
        var candidate = BuildCandidate();
        var pkt = ChannelProtocol.BuildDirectiveUpsert(_channel, candidate, _me, DateTimeOffset.Now);
        if (!pkt.FitsNoteLimit)
        {
            ShowError($"암호화 패킷 크기({pkt.ByteCount:N0}B)가 온톡 한도({NoteBytes.Limit:N0}B)를 초과합니다.");
            return;
        }
        ResultDirective = candidate;
        DialogResult = true;
    }

    private void ShowError(string msg)
    {
        _errorText.Text = msg;
        _errorText.Visibility = Visibility.Visible;
    }
}
