using System.Globalization;
using System.Reflection;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public sealed class DataExportService
{
    private const string EmbeddedTemplateResourceName = "DustEfficiencyTest.Core.Templates.Report.xlsx";
    private const int TemplateCycleRowStart = 16;
    private const int TemplateCycleRowCapacity = 26;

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
        sb.AppendLine($"# 测试模式,{GetTestModeDisplayName(session.TestMode)}");
        sb.AppendLine($"# 地刷宽度(mm),{session.BrushWidthMillimeters:F2},地板缝长度(m),{session.CreviceLengthMeters:F2}");
        sb.AppendLine(
            $"序号,采集次数,采集时间,整体相对时间(ms),本次相对时间(ms),触发({session.TriggerAddress}),距离({session.DistanceAddress}),起始位置({session.StartPositionAddress}),结束位置({session.EndPositionAddress}),曲线有效,压力({session.PressureAddress}),电压({session.VoltageAddress}),电流({session.CurrentAddress}),功率({session.PowerAddress}),电子秤(串口)");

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
        CancellationToken cancellationToken = default,
        string? templateFilePath = null)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            CopyTemplateToTarget(filePath, templateFilePath);

            using var document = SpreadsheetDocument.Open(filePath, isEditable: true);
            var workbookPart = document.WorkbookPart ?? throw new InvalidOperationException("Excel 模板工作簿无效。");
            var sheets = workbookPart.Workbook.Sheets?.Elements<Sheet>().ToList()
                         ?? throw new InvalidOperationException("Excel 模板中未找到工作表。");
            var mainSheet = sheets.First();
            var mainWorksheetPart = (WorksheetPart)workbookPart.GetPartById(mainSheet.Id!);

            var cycleGroups = samples
                .GroupBy(s => Math.Max(1, s.CycleNumber))
                .OrderBy(g => g.Key)
                .Select(g => (CycleNumber: g.Key, AllPoints: g.ToList(), CurvePoints: SelectCurvePoints(g)))
                .ToList();

            FillHeaderArea(mainWorksheetPart, session, samples, cycleGroups);
            FillCyclesArea(mainWorksheetPart, cycleGroups, cancellationToken);
            FillResultArea(mainWorksheetPart, session, samples, cycleGroups);
            mainWorksheetPart.Worksheet.Save();

            if (sheets.Count >= 2)
            {
                var detailSheet = sheets[1];
                detailSheet.Name = "原始数据明细";
                var detailPart = (WorksheetPart)workbookPart.GetPartById(detailSheet.Id!);
                FillRawDetailsSheet(detailPart, session, samples, cancellationToken);
                detailPart.Worksheet.Save();
            }

            workbookPart.Workbook.Save();
        }, cancellationToken);
    }

    public static string CreateUniqueReportPath(string outputDirectory, DateTime? timestamp = null)
    {
        Directory.CreateDirectory(outputDirectory);
        var now = timestamp ?? DateTime.Now;
        var baseName = $"Report_{now:yyyyMMdd_HHmmss}";
        var path = Path.Combine(outputDirectory, $"{baseName}.xlsx");
        if (!File.Exists(path))
        {
            return path;
        }

        path = Path.Combine(outputDirectory, $"{baseName}_{now:fff}.xlsx");
        if (!File.Exists(path))
        {
            return path;
        }

        var suffix = 1;
        while (true)
        {
            path = Path.Combine(outputDirectory, $"{baseName}_{suffix:D3}.xlsx");
            if (!File.Exists(path))
            {
                return path;
            }
            suffix++;
        }
    }

    private static void CopyTemplateToTarget(string targetFilePath, string? templateFilePath)
    {
        var directory = Path.GetDirectoryName(targetFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (!string.IsNullOrWhiteSpace(templateFilePath))
        {
            if (!File.Exists(templateFilePath))
            {
                throw new FileNotFoundException($"未找到配置的 Excel 报表模板: {templateFilePath}", templateFilePath);
            }

            File.Copy(templateFilePath, targetFilePath, overwrite: true);
            return;
        }

        var localTemplatePath = Path.Combine(AppContext.BaseDirectory, "Templates", "Report.xlsx");
        if (File.Exists(localTemplatePath))
        {
            File.Copy(localTemplatePath, targetFilePath, overwrite: true);
            return;
        }

        var assembly = typeof(DataExportService).Assembly;
        using var resourceStream = assembly.GetManifestResourceStream(EmbeddedTemplateResourceName)
            ?? throw new FileNotFoundException($"未找到内嵌 Excel 报表模板: {EmbeddedTemplateResourceName}");
        using var output = File.Create(targetFilePath);
        resourceStream.CopyTo(output);
    }

    private static List<MeasurementSample> SelectCurvePoints(IEnumerable<MeasurementSample> cycleSamples)
    {
        var all = cycleSamples.ToList();
        var inRange = all.Where(s => s.IsInPositionRange).ToList();
        return inRange.Count > 0 ? inRange : all;
    }

    private static List<MeasurementSample> FitToTemplateRows(IReadOnlyList<MeasurementSample> points)
    {
        if (points.Count <= TemplateCycleRowCapacity)
        {
            return points.ToList();
        }

        var sampled = new List<MeasurementSample>(TemplateCycleRowCapacity);
        for (var i = 0; i < TemplateCycleRowCapacity; i++)
        {
            var idx = (int)Math.Round(i * (points.Count - 1.0) / (TemplateCycleRowCapacity - 1.0));
            sampled.Add(points[idx]);
        }

        return sampled;
    }

    private static void FillHeaderArea(
        WorksheetPart worksheetPart,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups)
    {
        var maxPower = samples.Count > 0 ? samples.Max(s => s.Power) : 0f;
        var avgPower = samples.Count > 0 ? samples.Average(s => s.Power) : 0f;
        var latestVoltage = samples.Count > 0 ? samples[^1].Voltage : 0f;
        var avgVoltage = samples.Count > 0 ? samples.Average(s => s.Voltage) : 220f;
        var startPos = samples.Count > 0 ? samples[0].StartPosition : 0;
        var endPos = samples.Count > 0 ? samples[0].EndPosition : 0;
        var length = Math.Max(0, endPos - startPos);
        var vacuumCount = Math.Max(session.CompletedCycleCount, cycleGroups.Count);

        var values = new Dictionary<string, string>
        {
            ["R2"] = session.SessionName,
            ["R3"] = string.Empty,
            ["R4"] = "实验室",
            ["R5"] = GetTestModeDisplayName(session.TestMode),
            ["R6"] = "OP001",
            ["D8"] = "吸尘器吸尘能力测试",
            ["H8"] = "0.00",
            ["L8"] = "0.00",
            ["P8"] = "0",
            ["T8"] = "0.00",
            ["D9"] = "0.00",
            ["H9"] = "0",
            ["L9"] = startPos.ToString("F2", CultureInfo.InvariantCulture),
            ["P9"] = length.ToString("F2", CultureInfo.InvariantCulture),
            ["T9"] = vacuumCount.ToString(CultureInfo.InvariantCulture),
            ["D11"] = (avgVoltage > 0 ? avgVoltage : 220f).ToString("F2", CultureInfo.InvariantCulture),
            ["H11"] = "50",
            ["L11"] = maxPower.ToString("F2", CultureInfo.InvariantCulture),
            ["P11"] = avgPower.ToString("F2", CultureInfo.InvariantCulture),
            ["T11"] = latestVoltage.ToString("F2", CultureInfo.InvariantCulture)
        };

        foreach (var pair in values)
        {
            SetCell(worksheetPart, pair.Key, pair.Value);
        }
    }

    private static void FillCyclesArea(
        WorksheetPart worksheetPart,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        CancellationToken cancellationToken)
    {
        var columnsToRender = Math.Clamp(Math.Max(5, cycleGroups.Count), 5, 10);

        for (var j = 0; j < columnsToRender; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var timeCol = ColumnFromNumber(2 + j * 4);
            var posCol = ColumnFromNumber(3 + j * 4);
            var powerCol = ColumnFromNumber(4 + j * 4);
            var pullCol = ColumnFromNumber(5 + j * 4);

            var hasGroup = j < cycleGroups.Count;
            if (j >= 5 && hasGroup)
            {
                SetCell(worksheetPart, $"{timeCol}13", $"周期：{cycleGroups[j].CycleNumber}");
                SetCell(worksheetPart, $"{timeCol}14", "时间");
                SetCell(worksheetPart, $"{posCol}14", "位置");
                SetCell(worksheetPart, $"{powerCol}14", "功率");
                SetCell(worksheetPart, $"{pullCol}14", "移动阻力");
                SetCell(worksheetPart, $"{timeCol}15", "ms");
                SetCell(worksheetPart, $"{posCol}15", "mm");
                SetCell(worksheetPart, $"{powerCol}15", "W");
                SetCell(worksheetPart, $"{pullCol}15", "N");
            }
            else if (hasGroup)
            {
                SetCell(worksheetPart, $"{timeCol}13", $"周期：{cycleGroups[j].CycleNumber}");
            }

            var rowPoints = hasGroup ? FitToTemplateRows(cycleGroups[j].CurvePoints) : new List<MeasurementSample>();
            for (var k = 0; k < TemplateCycleRowCapacity; k++)
            {
                var row = TemplateCycleRowStart + k;
                if (k < rowPoints.Count)
                {
                    var pt = rowPoints[k];
                    SetCell(worksheetPart, $"{timeCol}{row}", pt.CycleElapsedMs.ToString("F0", CultureInfo.InvariantCulture));
                    SetCell(worksheetPart, $"{posCol}{row}", pt.Distance.ToString("F2", CultureInfo.InvariantCulture));
                    SetCell(worksheetPart, $"{powerCol}{row}", pt.Power.ToString("F2", CultureInfo.InvariantCulture));
                    SetCell(worksheetPart, $"{pullCol}{row}", pt.Pressure.ToString("F2", CultureInfo.InvariantCulture));
                }
                else
                {
                    if (hasGroup)
                    {
                        SetCell(worksheetPart, $"{timeCol}{row}", null);
                    }
                    SetCell(worksheetPart, $"{posCol}{row}", null);
                    SetCell(worksheetPart, $"{powerCol}{row}", null);
                    SetCell(worksheetPart, $"{pullCol}{row}", null);
                }
            }
        }
    }

    private static void FillResultArea(
        WorksheetPart worksheetPart,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups)
    {
        var durationCells = new[] { "D43", "H43", "L43", "P43", "T43" };
        var avgPowerCells = new[] { "D44", "H44", "L44", "P44", "T44" };
        var cycleDurations = new List<double>();
        var cycleAvgPowers = new List<float>();

        var cyclePowerAverages = new List<double>();
        for (var i = 0; i < cycleGroups.Count; i++)
        {
            var avgPower = CarpetCleaningEnergyCalculator.CalculateTimeWeightedAveragePower(
                cycleGroups[i].CurvePoints);
            if (avgPower > 0d)
            {
                cyclePowerAverages.Add(avgPower);
            }
        }

        for (var i = 0; i < 5; i++)
        {
            if (i < cycleGroups.Count && cycleGroups[i].AllPoints.Count > 0)
            {
                var allPts = cycleGroups[i].AllPoints;
                var durationSec = Math.Max(0.0, allPts.Max(p => p.CycleElapsedMs) / 1000.0);
                var avgPwr = (float)Math.Round(
                    CarpetCleaningEnergyCalculator.CalculateTimeWeightedAveragePower(cycleGroups[i].CurvePoints),
                    2);
                cycleDurations.Add(durationSec);
                cycleAvgPowers.Add(avgPwr);
                SetCell(worksheetPart, durationCells[i], durationSec.ToString("F1", CultureInfo.InvariantCulture));
                SetCell(worksheetPart, avgPowerCells[i], avgPwr.ToString("F2", CultureInfo.InvariantCulture));
            }
            else
            {
                SetCell(worksheetPart, durationCells[i], "0.0");
                SetCell(worksheetPart, avgPowerCells[i], "0.00");
            }
        }

        var totalDuration = cycleDurations.Count > 0 ? cycleDurations.Sum() : 0.0;
        var overallAvgPower = cycleAvgPowers.Any(v => v > 0f)
            ? (float)Math.Round(cycleAvgPowers.Where(v => v > 0f).Average(), 2)
            : 0f;

        SetCell(worksheetPart, "D45", totalDuration.ToString("F1", CultureInfo.InvariantCulture));
        SetCell(worksheetPart, "H45", overallAvgPower.ToString("F2", CultureInfo.InvariantCulture));
        var unitEnergyConsumption = cyclePowerAverages.Count > 0 && session.BrushWidthMillimeters > 0f
            ? new CarpetCleaningEnergyCalculator()
                .Calculate(session.BrushWidthMillimeters / 1000d, cyclePowerAverages, session.TestMode)
                .EnergyConsumptionFor1SquareMeter
            : 0d;
        SetCell(
            worksheetPart,
            "L45",
            unitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture));

        var hasManualOrCapturedWeights =
            Math.Abs(session.DustWeight) > 0.0001f ||
            Math.Abs(session.BinEmptyWeight) > 0.0001f ||
            Math.Abs(session.BinAfterWeight) > 0.0001f;

        var dustWeight = hasManualOrCapturedWeights ? session.DustWeight : 0f;
        var useScaleSamplesFallback =
            !hasManualOrCapturedWeights && session.TestMode == TestMode.Carpet;
        var binEmpty = hasManualOrCapturedWeights
            ? session.BinEmptyWeight
            : (useScaleSamplesFallback && samples.Count > 0 ? samples[0].ScaleWeight : 0f);
        var binAfter = hasManualOrCapturedWeights
            ? session.BinAfterWeight
            : (useScaleSamplesFallback && samples.Count > 0 ? samples[^1].ScaleWeight : 0f);
        var calculation = DustCleaningCalculator.Calculate(
            session.TestMode,
            dustWeight,
            binEmpty,
            binAfter,
            session.BrushWidthMillimeters,
            session.CreviceLengthMeters);

        var (sectionTitle, step1Title, step2Title, step3Title, abilityTitle) = session.TestMode switch
        {
            TestMode.FloorCrevice => (
                "地板缝吸尘能力：",
                "板条净重（g）",
                "板条和灰总重（g）",
                "吸尘后板条重量（g）",
                "除尘能力（%）"),
            TestMode.HardFloor => (
                "硬地板吸尘能力：",
                "施加灰尘重量（g）",
                "干布净重（g）",
                "擦拭后干布重（g）",
                "吸尘率（%）"),
            _ => (
                "地毯吸尘能力：",
                "施加灰尘重量（g）",
                "尘桶净重（g）",
                "吸尘后尘桶重量（g）",
                "吸尘率（%）")
        };

        SetCell(worksheetPart, "B46", sectionTitle);
        SetCell(worksheetPart, "B47", step1Title);
        SetCell(worksheetPart, "D47", dustWeight.ToString("F2", CultureInfo.InvariantCulture));
        SetCell(worksheetPart, "F47", step2Title);
        SetCell(worksheetPart, "H47", binEmpty.ToString("F2", CultureInfo.InvariantCulture));
        SetCell(worksheetPart, "J47", step3Title);
        SetCell(worksheetPart, "L47", binAfter.ToString("F2", CultureInfo.InvariantCulture));
        SetCell(worksheetPart, "N47", "有效灰尘重量（g）");
        SetCell(worksheetPart, "P47", calculation.EffectiveDustWeight.ToString("F2", CultureInfo.InvariantCulture));
        SetCell(worksheetPart, "R47", abilityTitle);
        SetCell(worksheetPart, "T47", calculation.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture));
    }

    private static void FillRawDetailsSheet(
        WorksheetPart worksheetPart,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken)
    {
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
            "电子秤 (串口)"
        };

        for (var col = 0; col < headers.Length; col++)
        {
            SetCell(worksheetPart, $"{ColumnFromNumber(col + 1)}1", headers[col]);
        }

        for (var i = 0; i < samples.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = i + 2;
            var s = samples[i];
            SetCell(worksheetPart, $"A{row}", s.SampleIndex.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"B{row}", s.CycleNumber.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"C{row}", s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"D{row}", s.ElapsedMs.ToString("F1", CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"E{row}", s.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"F{row}", s.TriggerValue.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"G{row}", s.Distance.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"H{row}", s.StartPosition.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"I{row}", s.EndPosition.ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"J{row}", s.IsInPositionRange ? "是" : "否");
            SetCell(worksheetPart, $"K{row}", Math.Round(s.Pressure, 4).ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"L{row}", Math.Round(s.Voltage, 4).ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"M{row}", Math.Round(s.Current, 4).ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"N{row}", Math.Round(s.Power, 4).ToString(CultureInfo.InvariantCulture));
            SetCell(worksheetPart, $"O{row}", Math.Round(s.ScaleWeight, 4).ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string GetTestModeDisplayName(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    private static void SetCell(WorksheetPart worksheetPart, string cellReference, string? value)
    {
        var cell = GetOrCreateCell(worksheetPart, cellReference);
        if (string.IsNullOrWhiteSpace(value))
        {
            cell.CellValue = null;
            cell.DataType = null;
            return;
        }

        cell.CellValue = new CellValue(value);
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            cell.DataType = null;
        }
        else
        {
            cell.DataType = CellValues.String;
        }
    }

    private static Cell GetOrCreateCell(WorksheetPart worksheetPart, string cellReference)
    {
        var worksheet = worksheetPart.Worksheet;
        var sheetData = worksheet.GetFirstChild<SheetData>() ?? worksheet.AppendChild(new SheetData());
        var rowIndex = GetRowIndex(cellReference);

        Row? targetRow = null;
        Row? insertBeforeRow = null;
        foreach (var existingRow in sheetData.Elements<Row>())
        {
            var currentRowIndex = existingRow.RowIndex?.Value ?? 0;
            if (currentRowIndex == rowIndex)
            {
                targetRow = existingRow;
                break;
            }
            if (currentRowIndex > rowIndex)
            {
                insertBeforeRow = existingRow;
                break;
            }
        }

        if (targetRow is null)
        {
            targetRow = new Row { RowIndex = rowIndex };
            if (insertBeforeRow is not null)
            {
                sheetData.InsertBefore(targetRow, insertBeforeRow);
            }
            else
            {
                sheetData.AppendChild(targetRow);
            }
        }

        var targetColNumber = GetColumnNumber(cellReference);
        Cell? insertBeforeCell = null;
        foreach (var existingCell in targetRow.Elements<Cell>())
        {
            var existingRef = existingCell.CellReference?.Value;
            if (string.Equals(existingRef, cellReference, StringComparison.OrdinalIgnoreCase))
            {
                return existingCell;
            }

            if (existingRef is not null && GetColumnNumber(existingRef) > targetColNumber)
            {
                insertBeforeCell = existingCell;
                break;
            }
        }

        var newCell = new Cell { CellReference = cellReference };
        if (insertBeforeCell is not null)
        {
            targetRow.InsertBefore(newCell, insertBeforeCell);
        }
        else
        {
            targetRow.AppendChild(newCell);
        }

        return newCell;
    }

    private static uint GetRowIndex(string cellReference)
    {
        var digits = new string(cellReference.Where(char.IsDigit).ToArray());
        return uint.TryParse(digits, out var result) ? result : 1u;
    }

    private static int GetColumnNumber(string cellReference)
    {
        var number = 0;
        foreach (var ch in cellReference)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                number = number * 26 + (ch - 'A' + 1);
            }
            else if (ch is >= 'a' and <= 'z')
            {
                number = number * 26 + (ch - 'a' + 1);
            }
        }

        return number;
    }

    private static string ColumnFromNumber(int number)
    {
        var stack = new Stack<char>();
        while (number > 0)
        {
            var remainder = (number - 1) % 26;
            stack.Push((char)('A' + remainder));
            number = (number - 1) / 26;
        }

        return new string(stack.ToArray());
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
