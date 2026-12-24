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
        var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
        var (_, step1Title, step2Title, step3Title, _) = GetWeighingTitles(session.TestMode);
        var weighingTexts = ResolveWeighingTexts(session, samples);

        var sb = new StringBuilder(128 + validSamples.Count * 128);
        sb.Append("触发,距离,起始位置,结束位置,压力,电压,电流,功率,电子秤(串口),")
          .Append(step1Title).Append(',')
          .Append(step2Title).Append(',')
          .Append(step3Title)
          .AppendLine();

        foreach (var s in validSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(s.TriggerValue.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Distance.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.StartPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.EndPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Pressure.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Voltage.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Current.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.Power.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.ScaleWeight.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
              .Append(weighingTexts[0]).Append(',')
              .Append(weighingTexts[1]).Append(',')
              .Append(weighingTexts[2])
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

            var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
            CopyTemplateToTarget(filePath, templateFilePath);

            using var document = SpreadsheetDocument.Open(filePath, isEditable: true);
            var workbookPart = document.WorkbookPart ?? throw new InvalidOperationException("Excel 模板工作簿无效。");
            var sheets = workbookPart.Workbook.Sheets?.Elements<Sheet>().ToList()
                         ?? throw new InvalidOperationException("Excel 模板中未找到工作表。");
            var mainSheet = sheets.First();
            var mainWorksheetPart = (WorksheetPart)workbookPart.GetPartById(mainSheet.Id!);

            var cycleGroups = validSamples
                .GroupBy(s => Math.Max(1, s.CycleNumber))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var points = g.ToList();
                    return (CycleNumber: g.Key, AllPoints: points, CurvePoints: points);
                })
                .ToList();

            var mainWriter = new WorksheetWriter(mainWorksheetPart);
            FillHeaderArea(mainWriter, session, validSamples, cycleGroups);
            FillCyclesArea(mainWriter, cycleGroups, cancellationToken);
            FillResultArea(mainWriter, session, validSamples, cycleGroups);
            mainWorksheetPart.Worksheet.Save();

            if (sheets.Count >= 2)
            {
                var detailSheet = sheets[1];
                detailSheet.Name = "原始数据明细";
                var detailPart = (WorksheetPart)workbookPart.GetPartById(detailSheet.Id!);
                FillRawDetailsSheet(detailPart, session, validSamples, cancellationToken);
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
        WorksheetWriter writer,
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
            writer.SetCell(pair.Key, pair.Value);
        }
    }

    private static void FillCyclesArea(
        WorksheetWriter writer,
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
                writer.SetCell($"{timeCol}13", $"周期：{cycleGroups[j].CycleNumber}");
                writer.SetCell($"{timeCol}14", "时间");
                writer.SetCell($"{posCol}14", "位置");
                writer.SetCell($"{powerCol}14", "功率");
                writer.SetCell($"{pullCol}14", "移动阻力");
                writer.SetCell($"{timeCol}15", "ms");
                writer.SetCell($"{posCol}15", "mm");
                writer.SetCell($"{powerCol}15", "W");
                writer.SetCell($"{pullCol}15", "N");
            }
            else if (hasGroup)
            {
                writer.SetCell($"{timeCol}13", $"周期：{cycleGroups[j].CycleNumber}");
            }

            var rowPoints = hasGroup ? FitToTemplateRows(cycleGroups[j].CurvePoints) : new List<MeasurementSample>();
            for (var k = 0; k < TemplateCycleRowCapacity; k++)
            {
                var row = TemplateCycleRowStart + k;
                if (k < rowPoints.Count)
                {
                    var pt = rowPoints[k];
                    writer.SetCell($"{timeCol}{row}", pt.CycleElapsedMs.ToString("F0", CultureInfo.InvariantCulture));
                    writer.SetCell($"{posCol}{row}", pt.Distance.ToString("F2", CultureInfo.InvariantCulture));
                    writer.SetCell($"{powerCol}{row}", pt.Power.ToString("F2", CultureInfo.InvariantCulture));
                    writer.SetCell($"{pullCol}{row}", pt.Pressure.ToString("F2", CultureInfo.InvariantCulture));
                }
                else
                {
                    if (hasGroup)
                    {
                        writer.SetCell($"{timeCol}{row}", null);
                    }
                    writer.SetCell($"{posCol}{row}", null);
                    writer.SetCell($"{powerCol}{row}", null);
                    writer.SetCell($"{pullCol}{row}", null);
                }
            }
        }
    }

    private static void FillResultArea(
        WorksheetWriter writer,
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
                writer.SetCell(durationCells[i], durationSec.ToString("F1", CultureInfo.InvariantCulture));
                writer.SetCell(avgPowerCells[i], avgPwr.ToString("F2", CultureInfo.InvariantCulture));
            }
            else
            {
                writer.SetCell(durationCells[i], "0.0");
                writer.SetCell(avgPowerCells[i], "0.00");
            }
        }

        var totalDuration = cycleDurations.Count > 0 ? cycleDurations.Sum() : 0.0;
        var overallAvgPower = cycleAvgPowers.Any(v => v > 0f)
            ? (float)Math.Round(cycleAvgPowers.Where(v => v > 0f).Average(), 2)
            : 0f;

        writer.SetCell("D45", totalDuration.ToString("F1", CultureInfo.InvariantCulture));
        writer.SetCell("H45", overallAvgPower.ToString("F2", CultureInfo.InvariantCulture));
        var unitEnergyConsumption = cyclePowerAverages.Count > 0 && session.BrushWidthMillimeters > 0f
            ? new CarpetCleaningEnergyCalculator()
                .Calculate(session.BrushWidthMillimeters / 1000d, cyclePowerAverages, session.TestMode)
                .EnergyConsumptionFor1SquareMeter
            : 0d;
        writer.SetCell(
            "L45",
            unitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture));

        var (dustWeight, binEmpty, binAfter) = ResolveWeighingResults(session, samples);
        var calculation = DustCleaningCalculator.Calculate(
            session.TestMode,
            dustWeight,
            binEmpty,
            binAfter,
            session.BrushWidthMillimeters,
            session.CreviceLengthMeters);

        var (sectionTitle, step1Title, step2Title, step3Title, abilityTitle) = GetWeighingTitles(session.TestMode);

        writer.SetCell("B46", sectionTitle);
        writer.SetCell("B47", step1Title);
        writer.SetCell("D47", dustWeight.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("F47", step2Title);
        writer.SetCell("H47", binEmpty.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("J47", step3Title);
        writer.SetCell("L47", binAfter.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("N47", "有效灰尘重量（g）");
        writer.SetCell("P47", calculation.EffectiveDustWeight.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("R47", abilityTitle);
        writer.SetCell("T47", calculation.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture));
    }

    /// <summary>按测试模式返回三步称重与除尘率的列标题。</summary>
    public static (
        string SectionTitle,
        string Step1Title,
        string Step2Title,
        string Step3Title,
        string AbilityTitle) GetWeighingTitles(TestMode mode) => mode switch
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

    /// <summary>把三次称重结果格式化为 CSV 单元格文本（F2）。</summary>
    public static string[] ResolveWeighingTexts(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples)
    {
        var (dustWeight, binEmpty, binAfter) = ResolveWeighingResults(session, samples);
        return new[]
        {
            dustWeight.ToString("F2", CultureInfo.InvariantCulture),
            binEmpty.ToString("F2", CultureInfo.InvariantCulture),
            binAfter.ToString("F2", CultureInfo.InvariantCulture)
        };
    }

    private static (float DustWeight, float BinEmpty, float BinAfter) ResolveWeighingResults(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples)
    {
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
        return (dustWeight, binEmpty, binAfter);
    }

    private static void FillRawDetailsSheet(
        WorksheetPart worksheetPart,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken)
    {
        // 清除模板明细表中可能残留的旧数据/旧列
        worksheetPart.Worksheet.GetFirstChild<SheetData>()?.RemoveAllChildren<Row>();
        var writer = new WorksheetWriter(worksheetPart);

        var (_, step1Title, step2Title, step3Title, _) = GetWeighingTitles(session.TestMode);
        var weighingTexts = ResolveWeighingTexts(session, samples);

        var headers = new[]
        {
            "序号",
            "采集次数",
            "采集时间",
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
            "电子秤 (串口)",
            step1Title,
            step2Title,
            step3Title
        };

        for (var col = 0; col < headers.Length; col++)
        {
            writer.SetCell($"{ColumnFromNumber(col + 1)}1", headers[col]);
        }

        for (var i = 0; i < samples.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = i + 2;
            var s = samples[i];
            writer.SetCell($"A{row}", s.SampleIndex.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"B{row}", s.CycleNumber.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"C{row}", s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
            writer.SetCell($"D{row}", s.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture));
            writer.SetCell($"E{row}", s.TriggerValue.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"F{row}", s.Distance.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"G{row}", s.StartPosition.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"H{row}", s.EndPosition.ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"I{row}", s.IsInPositionRange ? "是" : "否");
            writer.SetCell($"J{row}", Math.Round(s.Pressure, 4).ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"K{row}", Math.Round(s.Voltage, 4).ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"L{row}", Math.Round(s.Current, 4).ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"M{row}", Math.Round(s.Power, 4).ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"N{row}", Math.Round(s.ScaleWeight, 4).ToString(CultureInfo.InvariantCulture));
            writer.SetCell($"O{row}", weighingTexts[0]);
            writer.SetCell($"P{row}", weighingTexts[1]);
            writer.SetCell($"Q{row}", weighingTexts[2]);
        }
    }

    private static string GetTestModeDisplayName(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    /// <summary>
    /// 工作表写入器：缓存行索引，避免每写一个单元格都线性扫描整张表（明细表行数为 O(N²) 瓶颈所在）。
    /// </summary>
    private sealed class WorksheetWriter
    {
        private readonly SheetData _sheetData;
        private readonly SortedList<uint, Row> _rows = new();

        public WorksheetWriter(WorksheetPart worksheetPart)
        {
            var worksheet = worksheetPart.Worksheet;
            _sheetData = worksheet.GetFirstChild<SheetData>() ?? worksheet.AppendChild(new SheetData());
            foreach (var row in _sheetData.Elements<Row>())
            {
                var rowIndex = row.RowIndex?.Value ?? 0u;
                if (!_rows.ContainsKey(rowIndex))
                {
                    _rows.Add(rowIndex, row);
                }
            }
        }

        public void SetCell(string cellReference, string? value)
        {
            var cell = GetOrCreateCell(cellReference);
            if (string.IsNullOrWhiteSpace(value))
            {
                cell.CellValue = null;
                cell.DataType = null;
                return;
            }

            cell.CellValue = new CellValue(value);
            cell.DataType = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? null
                : CellValues.String;
        }

        private Cell GetOrCreateCell(string cellReference)
        {
            var rowIndex = GetRowIndex(cellReference);
            if (!_rows.TryGetValue(rowIndex, out var targetRow))
            {
                targetRow = new Row { RowIndex = rowIndex };
                var keys = _rows.Keys;
                var insertIndex = FindFirstKeyGreaterThan(keys, rowIndex);
                if (insertIndex < keys.Count)
                {
                    _sheetData.InsertBefore(targetRow, _rows.Values[insertIndex]);
                }
                else
                {
                    _sheetData.AppendChild(targetRow);
                }

                _rows.Add(rowIndex, targetRow);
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

        private static int FindFirstKeyGreaterThan(IList<uint> keys, uint value)
        {
            var low = 0;
            var high = keys.Count;
            while (low < high)
            {
                var mid = low + ((high - low) >> 1);
                if (keys[mid] <= value)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return low;
        }

        private static uint GetRowIndex(string cellReference)
        {
            uint result = 0;
            var hasDigit = false;
            foreach (var ch in cellReference)
            {
                if (ch is >= '0' and <= '9')
                {
                    hasDigit = true;
                    result = result * 10 + (uint)(ch - '0');
                }
            }

            return hasDigit ? result : 1u;
        }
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
}
