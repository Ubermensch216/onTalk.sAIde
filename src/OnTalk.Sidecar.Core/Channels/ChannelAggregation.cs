using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace OnTalk.Sidecar.Core.Channels;

public sealed record ChannelKpiSummary(
    int TotalDirectives,
    int OpenDirectives,
    int TotalReportSlots,
    int UnreadCount,
    int InProgressCount,
    int SubmittedCount,
    int RevisionRequestedCount,
    int ApprovedCount,
    int OverdueCount)
{
    public int CompletedCount => SubmittedCount + ApprovedCount;
    public double CompletionRate => TotalReportSlots == 0 ? 0 : Math.Round(CompletedCount * 100.0 / TotalReportSlots, 1);
}

public sealed record DirectiveSummaryRow(
    string DirectiveId,
    string Title,
    string DirectorName,
    DirectiveStatus Status,
    DateTimeOffset? DueAt,
    int TargetCount,
    int UnreadCount,
    int InProgressCount,
    int SubmittedCount,
    int RevisionRequestedCount,
    int ApprovedCount,
    int OverdueCount)
{
    public int CompletedCount => SubmittedCount + ApprovedCount;
    public double CompletionRate => TargetCount == 0 ? 0 : Math.Round(CompletedCount * 100.0 / TargetCount, 1);
    public string ProgressText => $"{CompletedCount}/{TargetCount} ({CompletionRate:0.#}%)";
}

public sealed record ReporterSummaryRow(
    string ReporterIdentity,
    string Name,
    string Title,
    string Organization,
    int AssignedCount,
    int CompletedCount,
    int ApprovedCount,
    int PendingCount,
    int OverdueCount)
{
    public double CompletionRate => AssignedCount == 0 ? 0 : Math.Round(CompletedCount * 100.0 / AssignedCount, 1);
}

public sealed record DepartmentSummaryRow(
    string Department,
    int ReporterCount,
    int AssignedCount,
    int CompletedCount,
    int OverdueCount)
{
    public double CompletionRate => AssignedCount == 0 ? 0 : Math.Round(CompletedCount * 100.0 / AssignedCount, 1);
}

public sealed record ChannelAggregationResult(
    ChannelKpiSummary Kpi,
    IReadOnlyList<DirectiveSummaryRow> ByDirective,
    IReadOnlyList<ReporterSummaryRow> ByReporter,
    IReadOnlyList<DepartmentSummaryRow> ByDepartment);

/// <summary>관리자 화면용 다차원 집계 계산 및 CSV/XLSX 내보내기.</summary>
public static class ChannelAggregation
{
    public static ChannelAggregationResult Compute(
        SpecialChannel channel,
        IReadOnlyList<ChannelDirective> directives,
        IReadOnlyList<ChannelReport> reports,
        DateTimeOffset now)
    {
        var activeDirectives = directives.Where(d => d.Status != DirectiveStatus.Draft && d.Status != DirectiveStatus.Canceled).ToList();
        var reportMap = reports.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var activeReporters = channel.ActiveReporters;

        int unread = 0, inProgress = 0, submitted = 0, revision = 0, approved = 0, overdue = 0, totalSlots = 0;
        var byDirective = new List<DirectiveSummaryRow>(activeDirectives.Count);
        var reporterStats = new Dictionary<string, (string Name, string Title, string Org, int Assigned, int Completed, int Approved, int Overdue)>(StringComparer.OrdinalIgnoreCase);

        foreach (var directive in activeDirectives)
        {
            var targets = activeReporters.Where(directive.TargetsReporter).ToList();
            // 퇴출/비활성 보고자라도 이미 보고 기록이 있으면 집계에 포함
            var extraReportRows = reports
                .Where(r => r.DirectiveId == directive.Id && !targets.Any(t => t.MatchesIdentity(r.ReporterIdentity)))
                .ToList();

            int dUnread = 0, dInProg = 0, dSubmitted = 0, dRev = 0, dApproved = 0, dOverdue = 0;
            var slotCount = targets.Count + extraReportRows.Count;
            totalSlots += slotCount;

            void CountSlot(string identity, string name, string title, string org, ChannelReport? report)
            {
                var status = report?.Status ?? ReportStatus.Unread;
                var isOverdue = directive.Status == DirectiveStatus.Open &&
                                directive.DueAt is { } due &&
                                now > due &&
                                status is not (ReportStatus.Submitted or ReportStatus.Approved);

                switch (status)
                {
                    case ReportStatus.Unread:
                    case ReportStatus.Read:
                        dUnread++; unread++; break;
                    case ReportStatus.InProgress:
                        dInProg++; inProgress++; break;
                    case ReportStatus.Submitted:
                        dSubmitted++; submitted++; break;
                    case ReportStatus.RevisionRequested:
                        dRev++; revision++; break;
                    case ReportStatus.Approved:
                        dApproved++; approved++; break;
                }
                if (isOverdue) { dOverdue++; overdue++; }

                var completed = status is ReportStatus.Submitted or ReportStatus.Approved ? 1 : 0;
                var app = status == ReportStatus.Approved ? 1 : 0;
                if (reporterStats.TryGetValue(identity, out var cur))
                {
                    reporterStats[identity] = (cur.Name, cur.Title, cur.Org,
                        cur.Assigned + 1, cur.Completed + completed, cur.Approved + app, cur.Overdue + (isOverdue ? 1 : 0));
                }
                else
                {
                    reporterStats[identity] = (name, title, org, 1, completed, app, isOverdue ? 1 : 0);
                }
            }

            foreach (var target in targets)
            {
                reportMap.TryGetValue(ChannelReport.BuildId(directive.Id, target.DisplayIdentity), out var report);
                CountSlot(target.DisplayIdentity, target.Name, target.Title, target.OrgLabel, report);
            }
            foreach (var extra in extraReportRows)
            {
                CountSlot(extra.ReporterIdentity, extra.ReporterName, extra.ReporterTitle, extra.ReporterOrg, extra);
            }

            byDirective.Add(new DirectiveSummaryRow(
                directive.Id, directive.Title, directive.DirectorName, directive.Status, directive.DueAt,
                slotCount, dUnread, dInProg, dSubmitted, dRev, dApproved, dOverdue));
        }

        var byReporter = reporterStats
            .Select(kv => new ReporterSummaryRow(
                kv.Key, kv.Value.Name, kv.Value.Title, kv.Value.Org,
                kv.Value.Assigned, kv.Value.Completed, kv.Value.Approved,
                kv.Value.Assigned - kv.Value.Completed, kv.Value.Overdue))
            .OrderByDescending(r => r.OverdueCount)
            .ThenBy(r => r.CompletionRate)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ToList();

        var byDepartment = byReporter
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Organization) ? "(소속 미지정)" : r.Organization, StringComparer.Ordinal)
            .Select(g => new DepartmentSummaryRow(
                g.Key,
                g.Count(),
                g.Sum(x => x.AssignedCount),
                g.Sum(x => x.CompletedCount),
                g.Sum(x => x.OverdueCount)))
            .OrderByDescending(d => d.OverdueCount)
            .ThenBy(d => d.CompletionRate)
            .ThenBy(d => d.Department, StringComparer.Ordinal)
            .ToList();

        var kpi = new ChannelKpiSummary(
            activeDirectives.Count,
            activeDirectives.Count(d => d.Status == DirectiveStatus.Open),
            totalSlots,
            unread, inProgress, submitted, revision, approved, overdue);

        return new(kpi, byDirective, byReporter, byDepartment);
    }

    /// <summary>Excel에서 바로 열 수 있는 UTF-8 BOM CSV 텍스트를 생성한다(수식 주입 방지 포함).</summary>
    public static string BuildDetailCsv(
        SpecialChannel channel,
        IReadOnlyList<ChannelDirective> directives,
        IReadOnlyList<ChannelReport> reports)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CsvRow(["채널명", "지시제목", "지시자", "지시상태", "처리기한", "보고자", "직급", "소속", "처리상태", "보고시각", "처리결과", "첨부파일", "지시자의견"]));
        var reportMap = reports.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var d in directives.Where(x => x.Status != DirectiveStatus.Draft))
        {
            var targets = channel.ActiveReporters.Where(d.TargetsReporter).ToList();
            foreach (var t in targets)
            {
                reportMap.TryGetValue(ChannelReport.BuildId(d.Id, t.DisplayIdentity), out var r);
                sb.AppendLine(CsvRow([
                    channel.Name,
                    d.Title,
                    d.DirectorName,
                    d.Status.ToKorean(),
                    d.DueAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                    t.Name,
                    t.Title,
                    t.OrgLabel,
                    (r?.Status ?? ReportStatus.Unread).ToKorean(),
                    r?.SubmittedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                    r?.ResultText ?? "",
                    r is null ? "" : string.Join("; ", r.Attachments.Select(a => a.FileName)),
                    r?.ReviewComment ?? "",
                ]));
            }
        }
        return sb.ToString();
    }

    public static void WriteCsvFile(string path, SpecialChannel channel, IReadOnlyList<ChannelDirective> directives, IReadOnlyList<ChannelReport> reports)
    {
        var csv = BuildDetailCsv(channel, directives, reports);
        File.WriteAllText(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    /// <summary>외부 라이브러리 없이 순수 OpenXML로 3개 시트(집계요약·지시별·보고상세) XLSX 파일을 생성한다.</summary>
    public static void WriteXlsxFile(
        string path,
        SpecialChannel channel,
        IReadOnlyList<ChannelDirective> directives,
        IReadOnlyList<ChannelReport> reports,
        DateTimeOffset now)
    {
        var agg = Compute(channel, directives, reports, now);

        var summaryRows = new List<IReadOnlyList<string>>
        {
            new[] { "항목", "값" },
            new[] { "채널명", channel.Name },
            new[] { "기준 시각", now.ToLocalTime().ToString("yyyy-MM-dd HH:mm") },
            new[] { "전체 지시 수", agg.Kpi.TotalDirectives.ToString() },
            new[] { "진행중 지시 수", agg.Kpi.OpenDirectives.ToString() },
            new[] { "전체 보고 대상 건수", agg.Kpi.TotalReportSlots.ToString() },
            new[] { "보고 완료(승인 포함)", agg.Kpi.CompletedCount.ToString() },
            new[] { "완료율(%)", $"{agg.Kpi.CompletionRate:0.#}%" },
            new[] { "미확인", agg.Kpi.UnreadCount.ToString() },
            new[] { "처리중", agg.Kpi.InProgressCount.ToString() },
            new[] { "보완요청", agg.Kpi.RevisionRequestedCount.ToString() },
            new[] { "지연(기한초과)", agg.Kpi.OverdueCount.ToString() },
        };

        var directiveRows = new List<IReadOnlyList<string>>
        {
            new[] { "지시제목", "지시자", "상태", "기한", "대상", "미확인", "처리중", "보고완료", "보완요청", "확인완료", "지연", "완료율(%)" },
        };
        foreach (var d in agg.ByDirective)
        {
            directiveRows.Add([
                d.Title, d.DirectorName, d.Status.ToKorean(),
                d.DueAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                d.TargetCount.ToString(), d.UnreadCount.ToString(), d.InProgressCount.ToString(),
                d.SubmittedCount.ToString(), d.RevisionRequestedCount.ToString(), d.ApprovedCount.ToString(),
                d.OverdueCount.ToString(), $"{d.CompletionRate:0.#}%",
            ]);
        }

        var detailRows = new List<IReadOnlyList<string>>
        {
            new[] { "지시제목", "지시자", "처리기한", "보고자", "직급", "소속", "처리상태", "보고시각", "처리결과", "첨부파일", "지시자의견" },
        };
        var reportMap = reports.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var d in directives.Where(x => x.Status != DirectiveStatus.Draft))
        {
            foreach (var t in channel.ActiveReporters.Where(d.TargetsReporter))
            {
                reportMap.TryGetValue(ChannelReport.BuildId(d.Id, t.DisplayIdentity), out var r);
                detailRows.Add([
                    d.Title, d.DirectorName, d.DueAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                    t.Name, t.Title, t.OrgLabel,
                    (r?.Status ?? ReportStatus.Unread).ToKorean(),
                    r?.SubmittedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "",
                    r?.ResultText ?? "",
                    r is null ? "" : string.Join("; ", r.Attachments.Select(a => a.FileName)),
                    r?.ReviewComment ?? "",
                ]);
            }
        }

        WriteWorkbook(path, [
            ("집계요약", summaryRows),
            ("지시별현황", directiveRows),
            ("보고상세", detailRows),
        ]);
    }

    private static string CsvRow(IReadOnlyList<string> values) =>
        string.Join(",", values.Select(CsvEscape));

    private static string CsvEscape(string raw)
    {
        var safe = SanitizeSpreadsheetText(raw);
        return safe.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : safe;
    }

    private static string SanitizeSpreadsheetText(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value[0] is '=' or '+' or '-' or '@' ? "'" + value : value;
    }

    private static void WriteWorkbook(string path, IReadOnlyList<(string Name, IReadOnlyList<IReadOnlyList<string>> Rows)> sheets)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        XNamespace mainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace relNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace pkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace ctNs = "http://schemas.openxmlformats.org/package/2006/content-types";

        var ctRoot = new XElement(ctNs + "Types",
            new XElement(ctNs + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ctNs + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(ctNs + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")));

        var wbSheets = new XElement(mainNs + "sheets");
        var wbRels = new XElement(pkgRelNs + "Relationships");

        for (var i = 0; i < sheets.Count; i++)
        {
            var idx = i + 1;
            ctRoot.Add(new XElement(ctNs + "Override",
                new XAttribute("PartName", $"/xl/worksheets/sheet{idx}.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
            wbSheets.Add(new XElement(mainNs + "sheet",
                new XAttribute("name", sheets[i].Name),
                new XAttribute("sheetId", idx),
                new XAttribute(relNs + "id", $"rId{idx}")));
            wbRels.Add(new XElement(pkgRelNs + "Relationship",
                new XAttribute("Id", $"rId{idx}"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", $"worksheets/sheet{idx}.xml")));

            WriteXmlEntry(zip, $"xl/worksheets/sheet{idx}.xml", BuildSheetXml(mainNs, sheets[i].Rows));
        }

        WriteXmlEntry(zip, "[Content_Types].xml", new XDocument(ctRoot));
        WriteXmlEntry(zip, "_rels/.rels", new XDocument(new XElement(pkgRelNs + "Relationships",
            new XElement(pkgRelNs + "Relationship",
                new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                new XAttribute("Target", "xl/workbook.xml")))));
        WriteXmlEntry(zip, "xl/workbook.xml", new XDocument(new XElement(mainNs + "workbook",
            new XAttribute(XNamespace.Xmlns + "r", relNs.NamespaceName), wbSheets)));
        WriteXmlEntry(zip, "xl/_rels/workbook.xml.rels", new XDocument(wbRels));
    }

    private static XDocument BuildSheetXml(XNamespace ns, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var sheetData = new XElement(ns + "sheetData");
        for (var r = 0; r < rows.Count; r++)
        {
            var rowEl = new XElement(ns + "row", new XAttribute("r", r + 1));
            for (var c = 0; c < rows[r].Count; c++)
            {
                var cellRef = ColumnLetter(c) + (r + 1);
                var safeText = SanitizeSpreadsheetText(rows[r][c]);
                rowEl.Add(new XElement(ns + "c",
                    new XAttribute("r", cellRef),
                    new XAttribute("t", "inlineStr"),
                    new XElement(ns + "is", new XElement(ns + "t", safeText))));
            }
            sheetData.Add(rowEl);
        }
        return new XDocument(new XElement(ns + "worksheet", sheetData));
    }

    private static string ColumnLetter(int zeroBased)
    {
        var sb = new StringBuilder();
        var n = zeroBased + 1;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static void WriteXmlEntry(ZipArchive zip, string entryName, XDocument doc)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        doc.Save(stream);
    }
}
