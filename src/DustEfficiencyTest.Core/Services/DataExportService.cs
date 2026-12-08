using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public sealed class DataExportService
{
    public async Task ExportToCsvAsync(
        string filePath,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 测试名称,{EscapeCsv(session.SessionName)}");
        sb.AppendLine($"# 开始时间,{session.StartTime:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"# 结束时间,{(session.EndTime.HasValue ? session.EndTime.Value.ToString("yyyy-MM-dd HH:mm:ss.fff") : "-")}");
        sb.AppendLine($"# PLC地址,{session.PlcIp}:{session.PlcPort},采样间隔(ms),{session.SampleIntervalMs}");
        sb.AppendLine($"# 采集次数,{session.CompletedCycleCount}/{session.TargetCycleCount},次数地址,{session.CycleCountAddress}");
        sb.AppendLine(
            $"序号,采集次数,采集时间,整体相对时间(ms),本次相对时间(ms),触发({session.TriggerAddress}),距离({session.DistanceAddress}),起始位置({session.StartPositionAddress}),结束位置({session.EndPositionAddress}),曲线有效,压力({session.PressureAddress}),电压({session.VoltageAddress}),电流({session.CurrentAddress}),功率({session.PowerAddress}),电子秤({session.ScaleAddress})");

        foreach (var s in samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(s.SampleIndex.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.CycleNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.ElapsedMs.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.TriggerValue.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Distance.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.StartPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.EndPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.IsInPositionRange ? "是" : "否").Append(',')
              .Append(s.Pressure.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Voltage.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Current.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Power.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.ScaleWeight.ToString("F4", CultureInfo.InvariantCulture))
              .AppendLine();
        }

        // UTF-8 with BOM so Microsoft Excel renders Chinese headers properly
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(filePath, sb.ToString(), utf8Bom, cancellationToken).ConfigureAwait(false);
    }

    public Task ExportToExcelAsync(
        string filePath,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var workbook = new XLWorkbook();

            // Sheet 1: Measurement Data
            var dataSheet = workbook.Worksheets.Add("测试数据");
            var headers = new[]
            {
                "序号",
                "采集次数",
                "采集时间",
                "整体相对时间 (ms)",
                "本次相对时间 (ms)",
                $"触发 ({session.TriggerAddress})",
                $"距离 ({session.DistanceAddress})",
                $"起始位置 ({session.StartPositionAddress})",
                $"结束位置 ({session.EndPositionAddress})",
                "曲线有效",
                $"压力 ({session.PressureAddress})",
                $"电压 ({session.VoltageAddress})",
                $"电流 ({session.CurrentAddress})",
                $"功率 ({session.PowerAddress})",
                $"电子秤 ({session.ScaleAddress})"
            };

            for (var col = 0; col < headers.Length; col++)
            {
                var cell = dataSheet.Cell(1, col + 1);
                cell.Value = headers[col];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F4E78");
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            dataSheet.SheetView.FreezeRows(1);

            for (var i = 0; i < samples.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = i + 2;
                var s = samples[i];

                dataSheet.Cell(row, 1).Value = s.SampleIndex;
                dataSheet.Cell(row, 2).Value = s.CycleNumber;
                dataSheet.Cell(row, 3).Value = s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                dataSheet.Cell(row, 4).Value = s.ElapsedMs;
                dataSheet.Cell(row, 5).Value = s.CycleElapsedMs;
                dataSheet.Cell(row, 6).Value = s.TriggerValue;
                dataSheet.Cell(row, 7).Value = s.Distance;
                dataSheet.Cell(row, 8).Value = s.StartPosition;
                dataSheet.Cell(row, 9).Value = s.EndPosition;
                dataSheet.Cell(row, 10).Value = s.IsInPositionRange ? "是" : "否";
                dataSheet.Cell(row, 11).Value = Math.Round(s.Pressure, 4);
                dataSheet.Cell(row, 12).Value = Math.Round(s.Voltage, 4);
                dataSheet.Cell(row, 13).Value = Math.Round(s.Current, 4);
                dataSheet.Cell(row, 14).Value = Math.Round(s.Power, 4);
                dataSheet.Cell(row, 15).Value = Math.Round(s.ScaleWeight, 4);
            }

            dataSheet.Columns().AdjustToContents();

            // Sheet 2: Session Overview & Statistics
            var summarySheet = workbook.Worksheets.Add("测试概览");
            var metaRows = new (string Label, object Value)[]
            {
                ("测试名称", session.SessionName),
                ("开始时间", session.StartTime.ToString("yyyy-MM-dd HH:mm:ss.fff")),
                ("结束时间", session.EndTime?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "-"),
                ("PLC 地址", $"{session.PlcIp}:{session.PlcPort}"),
                ("采样间隔 (ms)", session.SampleIntervalMs),
                ("触发地址", session.TriggerAddress),
                ("采集次数地址", session.CycleCountAddress),
                ("目标采集次数", session.TargetCycleCount),
                ("完成采集次数", session.CompletedCycleCount),
                ("距离地址", session.DistanceAddress),
                ("压力地址", session.PressureAddress),
                ("电压地址", session.VoltageAddress),
                ("电流地址", session.CurrentAddress),
                ("功率地址", session.PowerAddress),
                ("电子秤地址", session.ScaleAddress),
                ("采集起始位置地址", session.StartPositionAddress),
                ("采集结束位置地址", session.EndPositionAddress),
                ("总采样点数", samples.Count),
                ("曲线有效点数", samples.Count(x => x.IsInPositionRange))
            };

            for (var i = 0; i < metaRows.Length; i++)
            {
                summarySheet.Cell(i + 1, 1).Value = metaRows[i].Label;
                summarySheet.Cell(i + 1, 1).Style.Font.Bold = true;
                summarySheet.Cell(i + 1, 2).Value = XLCellValue.FromObject(metaRows[i].Value);
            }

            if (samples.Count > 0)
            {
                var startRow = metaRows.Length + 2;
                summarySheet.Cell(startRow, 1).Value = "指标";
                summarySheet.Cell(startRow, 2).Value = "最小值";
                summarySheet.Cell(startRow, 3).Value = "最大值";
                summarySheet.Cell(startRow, 4).Value = "平均值";
                summarySheet.Range(startRow, 1, startRow, 4).Style.Font.Bold = true;

                WriteStatRow(summarySheet, startRow + 1, "距离", samples.Select(x => (double)x.Distance));
                WriteStatRow(summarySheet, startRow + 2, "压力", samples.Select(x => (double)x.Pressure));
                WriteStatRow(summarySheet, startRow + 3, "电压", samples.Select(x => (double)x.Voltage));
                WriteStatRow(summarySheet, startRow + 4, "电流", samples.Select(x => (double)x.Current));
                WriteStatRow(summarySheet, startRow + 5, "功率", samples.Select(x => (double)x.Power));
                WriteStatRow(summarySheet, startRow + 6, "电子秤", samples.Select(x => (double)x.ScaleWeight));
            }

            summarySheet.Columns().AdjustToContents();
            workbook.SaveAs(filePath);
        }, cancellationToken);
    }

    private static void WriteStatRow(IXLWorksheet sheet, int row, string name, IEnumerable<double> values)
    {
        var arr = values.ToArray();
        sheet.Cell(row, 1).Value = name;
        sheet.Cell(row, 2).Value = Math.Round(arr.Min(), 4);
        sheet.Cell(row, 3).Value = Math.Round(arr.Max(), 4);
        sheet.Cell(row, 4).Value = Math.Round(arr.Average(), 4);
    }

    private static string EscapeCsv(string input)
    {
        if (input.Contains(',') || input.Contains('"') || input.Contains('\n'))
        {
            return $"\"{input.Replace("\"", "\"\"")}\"";
        }
        return input;
    }
}
