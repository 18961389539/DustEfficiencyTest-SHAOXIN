using System.Globalization;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 导出历史数据页面的筛选汇总（Excel），便于批量归档与二次分析。
/// 不替代正式单条测试报表（Excel/PDF 模板报表），仅输出筛选结果与统计摘要。
/// </summary>
public sealed class HistorySummaryExportService
{
    public Task ExportAsync(
        string filePath,
        IReadOnlyList<TestSessionSummary> sessions,
        HistoryAnalysisService.HistoryAnalysisResult analysis,
        string filterDescription = "",
        CancellationToken cancellationToken = default,
        int? loadedSessionId = null,
        IReadOnlyList<HistoryAnalysisService.HistoryDailyStatistic>? dailyStatistics = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(analysis);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("导出路径不能为空。", nameof(filePath));
        }

        using var workbook = new XLWorkbook();
        BuildSessionsSheet(workbook.AddWorksheet("筛选汇总"), sessions, analysis, filterDescription, loadedSessionId);
        BuildAnalysisSheet(workbook.AddWorksheet("统计与标准评定"), analysis, sessions.Count, dailyStatistics);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        workbook.SaveAs(filePath);
        return Task.CompletedTask;
    }

    private static void BuildSessionsSheet(
        IXLWorksheet sheet,
        IReadOnlyList<TestSessionSummary> sessions,
        HistoryAnalysisService.HistoryAnalysisResult analysis,
        string filterDescription,
        int? loadedSessionId)
    {
        sheet.Cell(1, 1).Value = "历史数据筛选汇总";
        sheet.Cell(1, 1).Style.Font.Bold = true;
        sheet.Cell(1, 1).Style.Font.FontSize = 16;
        sheet.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#1F6FEB");

        sheet.Cell(2, 1).Value = $"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        sheet.Cell(2, 3).Value = $"记录数：{sessions.Count} 条 · 筛选平均：{analysis.AverageAbilityPercent:F2}% · 异常记录：{analysis.OutlierCount} 条";
        if (!string.IsNullOrWhiteSpace(filterDescription))
        {
            sheet.Cell(3, 1).Value = $"筛选条件：{filterDescription}";
        }

        var headerRow = 5;
        var headers = new[]
        {
            "序号", "记录名称", "开始时间", "结束时间", "测试模式",
            "完成次数", "目标次数", "采样点", "撒灰量(g)", "除尘能力(%)",
            "较筛选平均(%)", "异常标记", "PLC 地址", "已加载主曲线"
        };
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(headerRow, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#21262D");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        for (var index = 0; index < sessions.Count; index++)
        {
            var session = sessions[index];
            var row = headerRow + 1 + index;
            var deviation = session.DustAbilityPercent - analysis.AverageAbilityPercent;
            var isOutlier = HistoryAnalysisService.IsOutlier(
                session.DustAbilityPercent, analysis.AverageAbilityPercent);

            sheet.Cell(row, 1).Value = index + 1;
            sheet.Cell(row, 2).Value = session.SessionName;
            sheet.Cell(row, 3).Value = session.StartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            sheet.Cell(row, 4).Value = session.EndTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
            sheet.Cell(row, 5).Value = HistoryAnalysisService.FormatMode(session.TestMode);
            sheet.Cell(row, 6).Value = session.CompletedCycleCount;
            sheet.Cell(row, 7).Value = session.TargetCycleCount;
            sheet.Cell(row, 8).Value = session.SampleCount;
            sheet.Cell(row, 9).Value = session.InitialDustWeight;
            sheet.Cell(row, 10).Value = session.DustAbilityPercent;
            sheet.Cell(row, 11).Value = deviation;
            sheet.Cell(row, 12).Value = isOutlier ? "偏离均值" : "";
            sheet.Cell(row, 13).Value = string.IsNullOrEmpty(session.PlcIp)
                ? ""
                : $"{session.PlcIp}:{session.PlcPort}";
            sheet.Cell(row, 14).Value = loadedSessionId == session.Id ? "是" : "";

            sheet.Cell(row, 9).Style.NumberFormat.Format = "0.00";
            sheet.Cell(row, 10).Style.NumberFormat.Format = "0.00";
            sheet.Cell(row, 11).Style.NumberFormat.Format = "+0.00;-0.00;0.00";

            if (isOutlier)
            {
                sheet.Range(row, 1, row, headers.Length).Style.Fill.BackgroundColor =
                    XLColor.FromHtml("#2A1619");
                sheet.Cell(row, 12).Style.Font.FontColor = XLColor.FromHtml("#FF7B72");
            }
            else if (index % 2 == 1)
            {
                sheet.Range(row, 1, row, headers.Length).Style.Fill.BackgroundColor =
                    XLColor.FromHtml("#111820");
            }
        }

        if (sessions.Count > 0)
        {
            var lastRow = headerRow + sessions.Count;
            sheet.Range(headerRow, 1, lastRow, headers.Length).SetAutoFilter();
            sheet.Cell(lastRow + 2, 10).Value = "平均";
            sheet.Cell(lastRow + 2, 10).Style.Font.Bold = true;
            sheet.Cell(lastRow + 2, 11).Value = analysis.AverageAbilityPercent;
            sheet.Cell(lastRow + 2, 11).Style.NumberFormat.Format = "0.00";
        }

        sheet.SheetView.FreezeRows(headerRow);
        sheet.Columns().AdjustToContents();
    }

    private static void BuildAnalysisSheet(
        IXLWorksheet sheet,
        HistoryAnalysisService.HistoryAnalysisResult analysis,
        int totalSessions,
        IReadOnlyList<HistoryAnalysisService.HistoryDailyStatistic>? dailyStatistics)
    {
        sheet.Cell(1, 1).Value = "模式统计与标准评定";
        sheet.Cell(1, 1).Style.Font.Bold = true;
        sheet.Cell(1, 1).Style.Font.FontSize = 14;
        sheet.Cell(2, 1).Value = $"共 {totalSessions} 条记录 · 异常阈值 ±{HistoryAnalysisService.OutlierDeviationThresholdPercent:F2} 个百分点";

        var modeHeaders = new[] { "测试模式", "记录数", "平均(%)", "中位(%)", "最低(%)", "最高(%)", "极差(%)" };
        WriteHeaderRow(sheet, 4, modeHeaders);
        for (var i = 0; i < analysis.ModeStatistics.Count; i++)
        {
            var stat = analysis.ModeStatistics[i];
            var row = 5 + i;
            sheet.Cell(row, 1).Value = stat.ModeText;
            sheet.Cell(row, 2).Value = stat.Count;
            sheet.Cell(row, 3).Value = stat.AverageAbilityPercent;
            sheet.Cell(row, 4).Value = stat.MedianAbilityPercent;
            sheet.Cell(row, 5).Value = stat.MinAbilityPercent;
            sheet.Cell(row, 6).Value = stat.MaxAbilityPercent;
            sheet.Cell(row, 7).Value = stat.SpreadPercent;
            for (var col = 3; col <= 7; col++)
            {
                sheet.Cell(row, col).Style.NumberFormat.Format = "0.00";
            }
        }

        var evalStart = 5 + Math.Max(analysis.ModeStatistics.Count, 1) + 2;
        sheet.Cell(evalStart - 1, 1).Value = "GB/T 38048.2-2021 多轮试验评定（按筛选结果）";
        sheet.Cell(evalStart - 1, 1).Style.Font.Bold = true;
        WriteHeaderRow(sheet, evalStart, ["测试模式", "适用条款", "计入次数", "需要次数", "均值(%)", "极差(%)", "判定结果", "说明"]);
        for (var i = 0; i < analysis.StandardEvaluations.Count; i++)
        {
            var eval = analysis.StandardEvaluations[i];
            var row = evalStart + 1 + i;
            sheet.Cell(row, 1).Value = eval.ModeText;
            sheet.Cell(row, 2).Value = eval.StandardClause;
            sheet.Cell(row, 3).Value = eval.TrialCount;
            sheet.Cell(row, 4).Value = eval.RequiredTrialCount;
            sheet.Cell(row, 5).Value = eval.AverageAbilityPercent;
            sheet.Cell(row, 6).Value = eval.SpreadPercent;
            sheet.Cell(row, 7).Value = eval.IsComplete
                ? "满足"
                : eval.RequiresAdditionalTrials ? "需追加试验" : "次数不足";
            sheet.Cell(row, 8).Value = eval.SummaryText;
            sheet.Cell(row, 5).Style.NumberFormat.Format = "0.00";
            sheet.Cell(row, 6).Style.NumberFormat.Format = "0.00";
            if (eval.IsComplete)
            {
                sheet.Cell(row, 7).Style.Font.FontColor = XLColor.FromHtml("#2EA043");
            }
            else
            {
                sheet.Cell(row, 7).Style.Font.FontColor = XLColor.FromHtml("#D29922");
            }
        }

        if (dailyStatistics is { Count: > 0 })
        {
            var dailyTitle = evalStart + analysis.StandardEvaluations.Count + 3;
            sheet.Cell(dailyTitle, 1).Value = "按测试日期统计";
            sheet.Cell(dailyTitle, 1).Style.Font.Bold = true;
            WriteHeaderRow(sheet, dailyTitle + 1,
                ["测试日期", "记录数", "平均(%)", "最低(%)", "最高(%)", "异常数"]);
            for (var i = 0; i < dailyStatistics.Count; i++)
            {
                var day = dailyStatistics[i];
                var row = dailyTitle + 2 + i;
                sheet.Cell(row, 1).Value = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                sheet.Cell(row, 2).Value = day.Count;
                sheet.Cell(row, 3).Value = day.AverageAbilityPercent;
                sheet.Cell(row, 4).Value = day.MinAbilityPercent;
                sheet.Cell(row, 5).Value = day.MaxAbilityPercent;
                sheet.Cell(row, 6).Value = day.OutlierCount;
                for (var col = 3; col <= 5; col++)
                {
                    sheet.Cell(row, col).Style.NumberFormat.Format = "0.00";
                }
            }
        }

        sheet.Columns().AdjustToContents();
    }

    private static void WriteHeaderRow(IXLWorksheet sheet, int row, string[] headers)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(row, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#21262D");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }
    }
}
