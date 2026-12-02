using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OnTalk.Sidecar.Core.Channels;

namespace OnTalk.Sidecar.App.Channels;

/// <summary>
/// 관리자 전용 화면.
/// 1) 전체 지시·보고 현황 조회 및 다차원 집계 관리(지시별/보고자별/부서별) + CSV/XLSX 내보내기.
/// 2) 채널 정보·참여자(조직도)·권한 편집(개설자는 별도 관리자 최대 3명 지정 가능), 보관/삭제, 누락자 채널 재배포.
/// </summary>
public sealed class AdminView : UserControl
{
    private readonly SpecialChannelCoordinator _coordinator;
    private readonly Window _owner;
    private readonly Action<string, bool> _setStatus;
    private readonly Action _reloadAll;
    private readonly Func<Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>>, Task> _runDispatch;

    private SpecialChannel? _channel;
    private string _aggMode = "Directive"; // Directive | Reporter | Department
    private string? _inspectDirectiveId;

    private readonly TabControl _subTabs = new();
    private readonly StackPanel _aggContainer = new();
    private readonly StackPanel _manageContainer = new();

    public AdminView(
        SpecialChannelCoordinator coordinator,
        Window owner,
        Action<string, bool> setStatus,
        Action reloadAll,
        Func<Func<Action<int, int, string>, CancellationToken, Task<ChannelSendResult>>, Task> runDispatch)
    {
        _coordinator = coordinator;
        _owner = owner;
        _setStatus = setStatus;
        _reloadAll = reloadAll;
        _runDispatch = runDispatch;

        _subTabs.Style = (Style)FindResource("PillTabs");
        _subTabs.Items.Add(new TabItem
        {
            Header = "지시·보고 현황 및 집계 관리",
            Content = new ScrollViewer { Content = _aggContainer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 4, 4, 8) },
        });
        _subTabs.Items.Add(new TabItem
        {
            Header = "채널 · 참여자(조직도) 관리",
            Content = new ScrollViewer { Content = _manageContainer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 4, 4, 8) },
        });
        Content = _subTabs;
    }

    public void Bind(SpecialChannel channel)
    {
        if (_channel?.Id != channel.Id) _inspectDirectiveId = null;
        _channel = channel;
        Refresh();
    }

    public void Refresh()
    {
        _aggContainer.Children.Clear();
        _manageContainer.Children.Clear();
        if (_channel is null) return;

        var directives = _coordinator.Store.GetDirectives(_channel.Id);
        var reports = _coordinator.Store.GetReports(_channel.Id);
        var agg = ChannelAggregation.Compute(_channel, directives, reports, DateTimeOffset.Now);

        BuildAggregationTab(agg, directives, reports);
        BuildManageTab();
    }

    private void BuildAggregationTab(
        ChannelAggregationResult agg,
        List<ChannelDirective> directives,
        List<ChannelReport> reports)
    {
        if (_channel is null) return;

        // 1. KPI 카드 4개
        var kpiGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        for (var i = 0; i < 4; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddKpi(kpiGrid, 0, "전체 지시", $"{agg.Kpi.TotalDirectives}건", $"진행중 {agg.Kpi.OpenDirectives}건", "AccentText");
        AddKpi(kpiGrid, 1, "보고 완료율", $"{agg.Kpi.CompletionRate:0.#}%", $"{agg.Kpi.CompletedCount} / {agg.Kpi.TotalReportSlots}건", "Success");
        AddKpi(kpiGrid, 2, "미확인 · 처리중", $"{agg.Kpi.UnreadCount + agg.Kpi.InProgressCount}건", $"보완요청 {agg.Kpi.RevisionRequestedCount}건", "Warn");
        AddKpi(kpiGrid, 3, "기한 초과(지연)", $"{agg.Kpi.OverdueCount}건", "마감 기한 경과 미보고", agg.Kpi.OverdueCount > 0 ? "Danger" : "Muted");
        _aggContainer.Children.Add(kpiGrid);

        // 2. 집계 기준 전환 + CSV/XLSX 내보내기
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var exportBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var csvBtn = new Button { Content = "CSV 내보내기", Style = (Style)FindResource("SmallButton") };
        csvBtn.Click += (_, _) => OnExportCsv(directives, reports);
        var xlsxBtn = new Button { Content = "XLSX 집계표 내보내기", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(6, 0, 0, 0) };
        xlsxBtn.Click += (_, _) => OnExportXlsx(directives, reports);
        exportBtns.Children.Add(csvBtn);
        exportBtns.Children.Add(xlsxBtn);
        DockPanel.SetDock(exportBtns, Dock.Right);
        bar.Children.Add(exportBtns);

        var modePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        modePanel.Children.Add(ModeBtn("지시별 현황", "Directive"));
        modePanel.Children.Add(ModeBtn("보고자별 현황", "Reporter"));
        modePanel.Children.Add(ModeBtn("부서별 현황", "Department"));
        bar.Children.Add(modePanel);
        _aggContainer.Children.Add(bar);

        // 3. 집계 테이블 카드
        var tableCard = new Border { Style = (Style)FindResource("Card") };
        var tableStack = new StackPanel();

        if (_aggMode == "Directive")
        {
            tableStack.Children.Add(new TextBlock { Text = "지시별 진행·완료 집계 (클릭하면 지시·보고 상세 확인)", Style = (Style)FindResource("SectionTitle") });
            if (agg.ByDirective.Count == 0)
            {
                tableStack.Children.Add(new TextBlock { Text = "발행된 지시가 없습니다.", Style = (Style)FindResource("Small") });
            }
            else
            {
                foreach (var row in agg.ByDirective)
                {
                    var isSel = _inspectDirectiveId == row.DirectiveId;
                    var item = new Border
                    {
                        Background = (Brush)FindResource(isSel ? "AccentSoft" : "SurfaceAlt"),
                        BorderBrush = (Brush)FindResource(isSel ? "Accent" : "Line"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 8, 12, 8),
                        Margin = new Thickness(0, 0, 0, 6),
                        Cursor = System.Windows.Input.Cursors.Hand,
                    };
                    var dock = new DockPanel();
                    var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    right.Children.Add(ChannelUiHelpers.Badge($"완료 {row.ProgressText}", row.CompletionRate >= 100 ? "SuccessSoft" : "AccentSoft", row.CompletionRate >= 100 ? "Success" : "AccentText"));
                    if (row.OverdueCount > 0)
                        right.Children.Add(ChannelUiHelpers.Badge($"지연 {row.OverdueCount}", "DangerSoft", "Danger"));
                    DockPanel.SetDock(right, Dock.Right);
                    dock.Children.Add(right);

                    var left = new StackPanel();
                    left.Children.Add(new TextBlock { Text = $"{row.Title}  [{row.Status.ToKorean()}]", FontWeight = FontWeights.SemiBold });
                    left.Children.Add(new TextBlock
                    {
                        Text = $"지시자: {row.DirectorName} · 미확인 {row.UnreadCount} · 처리중 {row.InProgressCount} · 보고완료 {row.SubmittedCount} · 확인완료 {row.ApprovedCount}" +
                               (row.DueAt is { } d ? $" · 기한 {d.ToLocalTime():MM-dd}" : ""),
                        Style = (Style)FindResource("Caption"),
                        Margin = new Thickness(0, 2, 0, 0),
                    });
                    dock.Children.Add(left);
                    item.Child = dock;

                    var capturedId = row.DirectiveId;
                    item.MouseLeftButtonUp += (_, _) => { _inspectDirectiveId = capturedId; Refresh(); };
                    tableStack.Children.Add(item);
                }
            }
        }
        else if (_aggMode == "Reporter")
        {
            tableStack.Children.Add(new TextBlock { Text = "보고자별 처리 집계", Style = (Style)FindResource("SectionTitle") });
            if (agg.ByReporter.Count == 0)
            {
                tableStack.Children.Add(new TextBlock { Text = "집계할 보고자 데이터가 없습니다.", Style = (Style)FindResource("Small") });
            }
            else
            {
                foreach (var r in agg.ByReporter)
                {
                    var item = new Border
                    {
                        Background = (Brush)FindResource("SurfaceAlt"),
                        BorderBrush = (Brush)FindResource("Line"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 8, 12, 8),
                        Margin = new Thickness(0, 0, 0, 6),
                    };
                    var dock = new DockPanel();
                    var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    right.Children.Add(ChannelUiHelpers.Badge($"완료율 {r.CompletionRate:0.#}%", r.CompletionRate >= 100 ? "SuccessSoft" : "AccentSoft", r.CompletionRate >= 100 ? "Success" : "AccentText"));
                    if (r.OverdueCount > 0)
                        right.Children.Add(ChannelUiHelpers.Badge($"지연 {r.OverdueCount}", "DangerSoft", "Danger"));
                    DockPanel.SetDock(right, Dock.Right);
                    dock.Children.Add(right);

                    var left = new StackPanel();
                    left.Children.Add(new TextBlock { Text = $"{r.Name} · {r.Title} ({r.Organization})", FontWeight = FontWeights.SemiBold });
                    left.Children.Add(new TextBlock
                    {
                        Text = $"할당 {r.AssignedCount}건 · 완료 {r.CompletedCount}건 (승인 {r.ApprovedCount}) · 미완료 {r.PendingCount}건",
                        Style = (Style)FindResource("Caption"),
                        Margin = new Thickness(0, 2, 0, 0),
                    });
                    dock.Children.Add(left);
                    item.Child = dock;
                    tableStack.Children.Add(item);
                }
            }
        }
        else
        {
            tableStack.Children.Add(new TextBlock { Text = "부서별 처리 집계", Style = (Style)FindResource("SectionTitle") });
            if (agg.ByDepartment.Count == 0)
            {
                tableStack.Children.Add(new TextBlock { Text = "집계할 부서 데이터가 없습니다.", Style = (Style)FindResource("Small") });
            }
            else
            {
                foreach (var dep in agg.ByDepartment)
                {
                    var item = new Border
                    {
                        Background = (Brush)FindResource("SurfaceAlt"),
                        BorderBrush = (Brush)FindResource("Line"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 8, 12, 8),
                        Margin = new Thickness(0, 0, 0, 6),
                    };
                    var dock = new DockPanel();
                    var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    right.Children.Add(ChannelUiHelpers.Badge($"{dep.CompletionRate:0.#}%", dep.CompletionRate >= 100 ? "SuccessSoft" : "AccentSoft", dep.CompletionRate >= 100 ? "Success" : "AccentText"));
                    if (dep.OverdueCount > 0)
                        right.Children.Add(ChannelUiHelpers.Badge($"지연 {dep.OverdueCount}", "DangerSoft", "Danger"));
                    DockPanel.SetDock(right, Dock.Right);
                    dock.Children.Add(right);

                    var left = new StackPanel();
                    left.Children.Add(new TextBlock { Text = $"{dep.Department} (보고자 {dep.ReporterCount}명)", FontWeight = FontWeights.SemiBold });
                    left.Children.Add(new TextBlock
                    {
                        Text = $"할당 {dep.AssignedCount}건 · 완료 {dep.CompletedCount}건 · 지연 {dep.OverdueCount}건",
                        Style = (Style)FindResource("Caption"),
                        Margin = new Thickness(0, 2, 0, 0),
                    });
                    dock.Children.Add(left);
                    item.Child = dock;
                    tableStack.Children.Add(item);
                }
            }
        }

        tableCard.Child = tableStack;
        _aggContainer.Children.Add(tableCard);

        // 4. 선택한 지시의 전체 보고 상세 드릴다운
        if (_inspectDirectiveId is not null && directives.FirstOrDefault(d => d.Id == _inspectDirectiveId) is { } inspected)
        {
            var detailCard = new Border { Style = (Style)FindResource("Card") };
            var ds = new StackPanel();
            ds.Children.Add(new TextBlock { Text = $"지시·보고 상세 확인 · {inspected.Title}", Style = (Style)FindResource("SectionTitle") });
            ds.Children.Add(new TextBlock { Text = $"지시자: {inspected.DirectorName} · 내용: {inspected.Content}", Style = (Style)FindResource("Body"), Margin = new Thickness(0, 0, 0, 10) });

            var reportMap = reports.Where(r => r.DirectiveId == inspected.Id).ToDictionary(r => r.ReporterIdentity, StringComparer.OrdinalIgnoreCase);
            foreach (var rep in _channel.ActiveReporters.Where(inspected.TargetsReporter))
            {
                reportMap.TryGetValue(rep.DisplayIdentity, out var r);
                var rb = new Border
                {
                    Background = (Brush)FindResource("SurfaceAlt"),
                    BorderBrush = (Brush)FindResource("Line"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6),
                };
                var rs = new StackPanel();
                var hd = new DockPanel();
                var b = ChannelUiHelpers.ReportStatusBadge(r?.Status ?? ReportStatus.Unread);
                DockPanel.SetDock(b, Dock.Right);
                hd.Children.Add(b);
                hd.Children.Add(new TextBlock { Text = $"{rep.Name} · {rep.Title} ({rep.OrgLabel})", FontWeight = FontWeights.SemiBold });
                rs.Children.Add(hd);
                rs.Children.Add(new TextBlock
                {
                    Text = r is null ? "아직 보고가 접수되지 않았습니다." : (string.IsNullOrWhiteSpace(r.ResultText) ? "(내용 없음)" : r.ResultText),
                    Style = (Style)FindResource("Small"),
                    Margin = new Thickness(0, 4, 0, 0),
                });
                if (r is { Attachments.Count: > 0 })
                {
                    rs.Children.Add(ChannelUiHelpers.BuildAttachmentViewer(_owner, _coordinator.Store, "Report", r.Id, Refresh));
                }
                rb.Child = rs;
                ds.Children.Add(rb);
            }
            detailCard.Child = ds;
            _aggContainer.Children.Add(detailCard);
        }
    }

    private void BuildManageTab()
    {
        if (_channel is null) return;
        var me = _coordinator.GetCurrentUserProfile();
        var myMember = _channel.FindMember(me);
        var isCreator = ChannelPermissions.CanDeleteChannel(myMember);
        var additionalAdmins = ChannelPermissions.CountAdditionalAdmins(_channel.Members);

        // 채널 요약 및 CRUD 액션 카드
        var infoCard = new Border { Style = (Style)FindResource("Card") };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "채널 정보 및 관리", Style = (Style)FindResource("SectionTitle") });
        stack.Children.Add(new TextBlock
        {
            Text = $"채널명: {_channel.Name}\n" +
                   $"설명: {(string.IsNullOrWhiteSpace(_channel.Description) ? "(없음)" : _channel.Description)}\n" +
                   $"상태: {_channel.Status.ToKorean()} · 버전 v{_channel.Revision} · 암호화 키 v{_channel.KeyVersion}\n" +
                   $"개설자(관리자): {_channel.CreatorName} · 별도 관리자: {additionalAdmins} / {ChannelPermissions.MaxAdditionalAdmins}명",
            Style = (Style)FindResource("Small"),
            Margin = new Thickness(0, 0, 0, 12),
        });

        var btns = new WrapPanel();
        var editBtn = new Button { Content = "채널 정보 · 참여자(조직도) 편집", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 0, 8, 6) };
        editBtn.Click += async (_, _) => await OnEditChannelAsync();
        btns.Children.Add(editBtn);

        var resendAllBtn = new Button { Content = "전체 참여자에게 설정 재배포", Margin = new Thickness(0, 0, 8, 6) };
        resendAllBtn.Click += async (_, _) => await OnResendSyncAsync(null);
        btns.Children.Add(resendAllBtn);

        var archiveBtn = new Button
        {
            Content = _channel.Status == ChannelStatus.Archived ? "채널 복원 (활성)" : "채널 보관",
            Margin = new Thickness(0, 0, 8, 6),
        };
        archiveBtn.Click += async (_, _) => await OnToggleArchiveAsync();
        btns.Children.Add(archiveBtn);

        var deleteBtn = new Button
        {
            Content = "채널 삭제 (개설자 전용)",
            Style = (Style)FindResource("DangerButton"),
            IsEnabled = isCreator,
            ToolTip = isCreator ? "채널을 삭제하고 참여자에게 삭제 상태를 배포합니다." : "채널 삭제는 개설자만 할 수 있습니다.",
            Margin = new Thickness(0, 0, 0, 6),
        };
        deleteBtn.Click += async (_, _) => await OnDeleteChannelAsync();
        btns.Children.Add(deleteBtn);

        stack.Children.Add(btns);
        infoCard.Child = stack;
        _manageContainer.Children.Add(infoCard);

        // 참여자 명단 카드
        var memCard = new Border { Style = (Style)FindResource("Card") };
        var mStack = new StackPanel();
        mStack.Children.Add(new TextBlock { Text = $"채널 참여자 ({_channel.ActiveMembers.Count}명)", Style = (Style)FindResource("SectionTitle") });

        foreach (var m in _channel.ActiveMembers)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(ChannelUiHelpers.Badge(m.RoleLabel, m.Roles.HasFlag(ChannelRole.Admin) ? "AccentSoft" : "PageBg", m.Roles.HasFlag(ChannelRole.Admin) ? "AccentText" : "Muted"));
            if (!m.Matches(me))
            {
                var resendOne = new Button { Content = "재배포", Style = (Style)FindResource("SmallButton") };
                var targetId = m.DisplayIdentity;
                resendOne.Click += async (_, _) => await OnResendSyncAsync([targetId]);
                right.Children.Add(resendOne);
            }
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);

            row.Children.Add(new TextBlock
            {
                Text = $"{m.Name}{(string.IsNullOrWhiteSpace(m.Title) ? "" : " · " + m.Title)}" + (m.OrgLabel.Length > 0 ? $"  ({m.OrgLabel})" : ""),
                VerticalAlignment = VerticalAlignment.Center,
            });
            mStack.Children.Add(row);
        }
        memCard.Child = mStack;
        _manageContainer.Children.Add(memCard);
    }

    private Button ModeBtn(string label, string mode)
    {
        var active = _aggMode == mode;
        var btn = new Button
        {
            Content = label,
            Style = (Style)FindResource(active ? "PrimaryButton" : "SmallButton"),
            Margin = new Thickness(0, 0, 6, 0),
        };
        btn.Click += (_, _) => { _aggMode = mode; Refresh(); };
        return btn;
    }

    private void AddKpi(Grid grid, int col, string title, string value, string sub, string valueBrushKey)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Margin = new Thickness(col == 0 ? 0 : 6, 0, 0, 0),
            Padding = new Thickness(12, 10, 12, 10),
        };
        var s = new StackPanel();
        s.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Caption") });
        s.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource(valueBrushKey),
            Margin = new Thickness(0, 2, 0, 2),
        });
        s.Children.Add(new TextBlock { Text = sub, Style = (Style)FindResource("Caption") });
        card.Child = s;
        Grid.SetColumn(card, col);
        grid.Children.Add(card);
    }

    private async Task OnEditChannelAsync()
    {
        if (_channel is null) return;
        var dlg = new ChannelEditDialog(_coordinator, _channel) { Owner = _owner };
        if (dlg.ShowDialog() != true || dlg.ResultChannel is not { } updated) return;
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSyncChannelAsync(_owner, updated, null, onProgress, ct));
        _reloadAll();
    }

    private async Task OnResendSyncAsync(IReadOnlyCollection<string>? onlyIdentities)
    {
        if (_channel is null) return;
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSyncChannelAsync(_owner, _channel, onlyIdentities, onProgress, ct));
    }

    private async Task OnToggleArchiveAsync()
    {
        if (_channel is null) return;
        var nextStatus = _channel.Status == ChannelStatus.Archived ? ChannelStatus.Active : ChannelStatus.Archived;
        var updated = _channel with
        {
            Status = nextStatus,
            Revision = _channel.Revision + 1,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSyncChannelAsync(_owner, updated, null, onProgress, ct));
        _reloadAll();
    }

    private async Task OnDeleteChannelAsync()
    {
        if (_channel is null) return;
        if (Dialogs.Show(_owner,
                $"스페셜 채널 ‘{_channel.Name}’을(를) 삭제하시겠습니까?\n삭제 상태가 참여자들에게 암호화 쪽지로 배포되며, 채널 목록에서 숨겨집니다.",
                "채널 삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }
        var deleted = _channel with
        {
            Status = ChannelStatus.Deleted,
            Revision = _channel.Revision + 1,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _runDispatch(async (onProgress, ct) =>
            await _coordinator.SaveAndSyncChannelAsync(_owner, deleted, null, onProgress, ct));
        _reloadAll();
    }

    private void OnExportCsv(List<ChannelDirective> directives, List<ChannelReport> reports)
    {
        if (_channel is null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "스페셜 채널 집계 CSV 내보내기",
            FileName = $"스페셜채널_{_channel.Name}_{DateTime.Now:yyyyMMdd}.csv",
            Filter = "CSV 파일 (*.csv)|*.csv",
        };
        if (dlg.ShowDialog(_owner) != true) return;
        try
        {
            ChannelAggregation.WriteCsvFile(dlg.FileName, _channel, directives, reports);
            _setStatus($"CSV 파일을 저장했습니다: {Path.GetFileName(dlg.FileName)}", true);
        }
        catch (IOException ex)
        {
            _setStatus("CSV 저장 실패: " + ex.Message, false);
        }
    }

    private void OnExportXlsx(List<ChannelDirective> directives, List<ChannelReport> reports)
    {
        if (_channel is null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "스페셜 채널 집계표 XLSX 내보내기",
            FileName = $"스페셜채널_집계_{_channel.Name}_{DateTime.Now:yyyyMMdd}.xlsx",
            Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
        };
        if (dlg.ShowDialog(_owner) != true) return;
        try
        {
            ChannelAggregation.WriteXlsxFile(dlg.FileName, _channel, directives, reports, DateTimeOffset.Now);
            _setStatus($"XLSX 집계표를 저장했습니다: {Path.GetFileName(dlg.FileName)}", true);
        }
        catch (IOException ex)
        {
            _setStatus("XLSX 저장 실패: " + ex.Message, false);
        }
    }
}
