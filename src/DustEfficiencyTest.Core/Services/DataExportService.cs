using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public sealed partial class DataExportService
{
    private const string EmbeddedTemplateResourceName = "DustEfficiencyTest.Core.Templates.Report.xlsx";
    private const int TemplateCycleRowStart = 16;
    /// <summary>模板中「原始数据」区块的容量：第 16~41 行共 26 行，第 42 行为「能耗：」汇总区。</summary>
    private const int TemplateCycleRowCapacity = 26;
    private const int TemplateCycleRowEnd = TemplateCycleRowStart + TemplateCycleRowCapacity - 1;
    /// <summary>模板中定义的周期数（B~U 列，5 个周期 ×4 列）。</summary>
    private const int TemplateCycleCount = 5;

    // 模板原始数据区每个周期占 4 列：时间 / 位置 / 功率 / 移动阻力
    private const int CycleColumnSpan = 4;
    private const int TemplateFirstColumnIndex = 2; // B 列
    private const int TemplateFirstCycleColumnIndex = TemplateFirstColumnIndex;
    private const int TimeColumnOffset = 0;
    private const int PositionColumnOffset = 1;
    private const int PowerColumnOffset = 2;
    private const int PressureColumnOffset = 3;

    public sealed record CycleEnergy(
        int CycleNumber,
        int PointCount,
        double DurationSeconds,
        float AveragePower);

    public sealed record EnergySummary(
        IReadOnlyList<CycleEnergy> Cycles,
        double TotalDurationSeconds,
        float OverallAveragePower,
        double UnitEnergyConsumption);

    /// <summary>
    /// 称重结果：逐项保留“是否已录入”的信息。缺失项不再用采样流里的电子秤数值自动回退，
    /// 展示为「—」，只有三项都录入且大于 0 时才计算吸尘/除尘率。
    /// </summary>
    internal sealed record WeighingSummary(
        bool HasDustWeight,
        float DustWeight,
        bool HasBinEmpty,
        float BinEmpty,
        bool HasBinAfter,
        float BinAfter,
        DustCleaningResult? Calculation)
    {
        public bool HasCompleteWeights => Calculation is not null;

        public string DustWeightText => HasDustWeight ? DustWeight.ToString("F2", CultureInfo.InvariantCulture) : "—";
        public string BinEmptyText => HasBinEmpty ? BinEmpty.ToString("F2", CultureInfo.InvariantCulture) : "—";
        public string BinAfterText => HasBinAfter ? BinAfter.ToString("F2", CultureInfo.InvariantCulture) : "—";
        public string AbilityText => Calculation is { } result
            ? result.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture)
            : "—";
    }

    public sealed record HeaderSummary(
        double StartPosition,
        double EndPosition,
        double Length,
        int VacuumCount,
        float MaxPower,
        float AveragePower,
        float LatestVoltage,
        float AverageVoltage,
        double AshSpreadStart = 0,
        double AshSpreadLength = 0,
        double AshPressStart = 0,
        double AshPressLength = 0,
        int AshSpreadDecimalPlaces = 0,
        int AshPressDecimalPlaces = 0,
        int AshSpreadCount = 0,
        int AshPressCount = 0);

    public Task ExportToExcelAsync(
        string filePath,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken = default,
        string? templateFilePath = null,
        ReportHeaderInfo? headerInfo = null)
    {
        var reportHeader = headerInfo ?? ReportHeaderInfo.Default;
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            // 先写同目录临时文件，成功后再原子替换目标文件，避免导出失败留下半成品。
            var tempPath = Path.Combine(
                targetDirectory ?? string.Empty,
                $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                CopyTemplateToTarget(tempPath, templateFilePath);
                using (var document = SpreadsheetDocument.Open(tempPath, isEditable: true))
                {
                    var workbookPart = document.WorkbookPart ?? throw new InvalidOperationException("Excel 模板工作簿无效。");
                    var sheetsElement = workbookPart.Workbook.Sheets
                        ?? throw new InvalidOperationException("Excel 模板中未找到工作表。");
                    var sheets = sheetsElement.Elements<Sheet>().ToList();
                    if (sheets.Count == 0)
                    {
                        throw new InvalidOperationException("Excel 模板中未找到工作表。");
                    }

                    var cycleGroups = BuildCycleGroups(validSamples);
                    WriteLegacyFormatSheets(workbookPart, sheetsElement, sheets, session, validSamples, cycleGroups, reportHeader, cancellationToken);
                    FixExtendedFileProperties(document);

                    workbookPart.Workbook.Save();
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }, cancellationToken);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不影响主流程的异常信息
        }
    }

    /// <summary>
    /// 模板的 docProps/app.xml 中 HeadingPairs / TitlesOfParts 是两个 size=0 的空向量，
    /// OpenXML schema 要求 NonEmptyStringVector（至少一个元素）。这里移除这两个空元素，
    /// 让 Excel 打开后按需自动重建，避免触发「文件已损坏，是否修复」提示。
    /// </summary>
    private static void FixExtendedFileProperties(SpreadsheetDocument document)
    {
        var propertiesPart = document.ExtendedFilePropertiesPart;
        var properties = propertiesPart?.Properties;
        if (properties is null)
        {
            return;
        }

        foreach (var element in properties.ChildElements.ToList())
        {
            if (element is DocumentFormat.OpenXml.ExtendedProperties.HeadingPairs or DocumentFormat.OpenXml.ExtendedProperties.TitlesOfParts &&
                element.InnerText.Length == 0)
            {
                properties.RemoveChild(element);
            }
        }

        propertiesPart!.Properties.Save();
    }

    private static void RemoveUnusedSheets(
        WorkbookPart workbookPart,
        Sheets sheetsElement,
        Sheet mainSheet,
        List<Sheet> sheets)
    {
        var detailSheet = sheets.Count >= 2 ? sheets[1] : null;
        foreach (var sheet in sheets)
        {
            if (ReferenceEquals(sheet, mainSheet) || ReferenceEquals(sheet, detailSheet))
            {
                continue;
            }

            var relationshipId = sheet.Id?.Value;
            if (relationshipId is not null)
            {
                var part = workbookPart.GetPartById(relationshipId);
                workbookPart.DeletePart(part);
            }

            sheetsElement.RemoveChild(sheet);
        }
    }

    /// <summary>生成与 Excel 报表内容一致的 PDF 报表（只包含有效区间内的采样点）。</summary>
    public Task ExportToPdfAsync(
        string filePath,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        CancellationToken cancellationToken = default,
        ReportHeaderInfo? headerInfo = null)
    {
        var reportHeader = headerInfo ?? ReportHeaderInfo.Default;
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
            var cycleGroups = BuildCycleGroups(validSamples);
            var header = ResolveHeaderSummary(session, validSamples, cycleGroups);
            var energy = ComputeEnergySummary(session, cycleGroups);
            var weighing = ResolveWeighing(session);

            cancellationToken.ThrowIfCancellationRequested();
            var pdfBytes = LegacyPdfReportBuilder.Build(
                session,
                validSamples,
                header,
                energy,
                weighing,
                reportHeader);

            cancellationToken.ThrowIfCancellationRequested();
            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrWhiteSpace(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            var tempPath = Path.Combine(
                targetDirectory ?? string.Empty,
                $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(tempPath, pdfBytes);
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }, cancellationToken);
    }

    private static List<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> BuildCycleGroups(
        IReadOnlyList<MeasurementSample> validSamples) =>
        validSamples
            .GroupBy(s => Math.Max(1, s.CycleNumber))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var points = g.ToList();
                return (CycleNumber: g.Key, AllPoints: points, CurvePoints: points);
            })
            .ToList();

    /// <summary>
    /// 计算周期能耗汇总：周期明细取全部周期（供 PDF 展示）；
    /// 总时长与平均功率按全部周期统计（Excel 报表中「累计时间1~5 / 平均功率1~5」只展示前 5 个周期，
    /// 第 45 行的「吸灰总时间 / 平均功率」覆盖全部周期，与 10 个周期时的实际数据一致）；
    /// 单位能耗按全部周期中平均功率 &gt; 0 的周期计算。
    /// </summary>
    private static EnergySummary ComputeEnergySummary(
        TestSessionSummary session,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups)
    {
        var cycles = new List<CycleEnergy>(cycleGroups.Count);
        var cyclePowerAverages = new List<double>();
        foreach (var group in cycleGroups)
        {
            var timeWeightedAveragePower =
                CarpetCleaningEnergyCalculator.CalculateTimeWeightedAveragePower(group.CurvePoints);
            if (timeWeightedAveragePower > 0d)
            {
                cyclePowerAverages.Add(timeWeightedAveragePower);
            }

            var durationSeconds = group.AllPoints.Count > 0
                ? Math.Max(0.0, group.AllPoints.Max(p => p.CycleElapsedMs) / 1000.0)
                : 0.0;
            cycles.Add(new CycleEnergy(
                group.CycleNumber,
                group.AllPoints.Count,
                durationSeconds,
                (float)Math.Round(timeWeightedAveragePower, 2)));
        }

        var totalDuration = cycles.Count > 0 ? cycles.Sum(c => c.DurationSeconds) : 0.0;
        var overallAveragePower = cycles.Any(c => c.AveragePower > 0f)
            ? (float)Math.Round(cycles.Where(c => c.AveragePower > 0f).Average(c => c.AveragePower), 2)
            : 0f;
        var unitEnergyConsumption = cyclePowerAverages.Count > 0 && session.BrushWidthMillimeters > 0f
            ? new CarpetCleaningEnergyCalculator()
                .Calculate(session.BrushWidthMillimeters / 1000d, cyclePowerAverages, session.TestMode)
                .EnergyConsumptionFor1SquareMeter
            : 0d;

        return new EnergySummary(cycles, totalDuration, overallAveragePower, unitEnergyConsumption);
    }

    private static HeaderSummary ResolveHeaderSummary(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups)
    {
        var maxPower = samples.Count > 0 ? samples.Max(s => s.Power) : 0f;
        // 电参数区的平均输入功率与能耗区的平均功率统一使用时间加权口径（按周期平均后再对各周期等权）。
        var avgPower = ComputeEnergySummary(session, cycleGroups).OverallAveragePower;
        var latestVoltage = samples.Count > 0 ? samples[^1].Voltage : 0f;
        var avgVoltage = samples.Count > 0 ? samples.Average(s => s.Voltage) : 220f;
        var startPos = samples.Count > 0 ? samples[0].StartPosition : 0;
        var endPos = samples.Count > 0 ? samples[0].EndPosition : 0;
        var length = Math.Max(0, endPos - startPos);
        var vacuumCount = Math.Max(session.CompletedCycleCount, cycleGroups.Count);
        return new HeaderSummary(
            startPos,
            endPos,
            length,
            vacuumCount,
            maxPower,
            avgPower,
            latestVoltage,
            avgVoltage,
            AshSpreadStart: session.AshSpreadStart,
            AshSpreadLength: Math.Max(0d, session.AshSpreadEnd - session.AshSpreadStart),
            AshPressStart: session.AshPressStart,
            AshPressLength: Math.Max(0d, session.AshPressEnd - session.AshPressStart),
            AshSpreadDecimalPlaces: session.AshSpreadDecimalPlaces,
            AshPressDecimalPlaces: session.AshPressDecimalPlaces,
            AshSpreadCount: session.AshSpreadCount,
            AshPressCount: session.AshPressCount);
    }

    public static string CreateUniqueReportPath(
        string outputDirectory,
        DateTime? timestamp = null,
        string extension = ".xlsx")
    {
        Directory.CreateDirectory(outputDirectory);
        var normalizedExtension = string.IsNullOrWhiteSpace(extension)
            ? ".xlsx"
            : extension.StartsWith('.') ? extension : "." + extension;
        var now = timestamp ?? DateTime.Now;
        var baseName = $"Report_{now:yyyyMMdd_HHmmss}";
        var path = Path.Combine(outputDirectory, $"{baseName}{normalizedExtension}");
        if (!File.Exists(path))
        {
            return path;
        }

        path = Path.Combine(outputDirectory, $"{baseName}_{now:fff}{normalizedExtension}");
        if (!File.Exists(path))
        {
            return path;
        }

        var suffix = 1;
        while (true)
        {
            path = Path.Combine(outputDirectory, $"{baseName}_{suffix:D3}{normalizedExtension}");
            if (!File.Exists(path))
            {
                return path;
            }
            suffix++;
        }
    }

    /// <summary>
    /// 修正模板中的文字瑕疵：标题 B2 带前导换行、单位写法不统一（HZ→Hz）、标签多余空格等。
    /// 内嵌模板与用户自定义模板都会经过这里，保证导出结果一致。
    /// 注意：标题 B2 是合并单元格区域的左上角，正文可能不在 SharedStringTable 而直接写在单元格里，
    /// 因此同时处理两者。
    /// </summary>
    private static void NormalizeTemplateLabels(WorkbookPart workbookPart, Worksheet worksheet)
    {
        static string Normalize(string value) => value
            .TrimStart('\r', '\n')
            .Replace("工作频率（HZ）", "工作频率（Hz）")
            .Replace("额定功率 （W）", "平均输入功率（W）")
            .Replace("测试电压（V） ", "测试电压（V）")
            .Replace("Frequency（HZ）", "Frequency（Hz）")
            .Replace("Nominal power （W）", "Average input power（W）");

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable;
        if (sharedStrings is not null)
        {
            var sharedStringsChanged = false;
            foreach (var item in sharedStrings.Elements<SharedStringItem>())
            {
                var text = item.InnerText;
                if (text.Length == 0)
                {
                    continue;
                }

                var normalized = Normalize(text);
                if (string.Equals(normalized, text, StringComparison.Ordinal))
                {
                    continue;
                }

                var plainText = item.GetFirstChild<Text>();
                if (plainText is not null && item.ChildElements.Count == 1)
                {
                    plainText.Text = normalized;
                    plainText.Space = SpaceProcessingModeValues.Preserve;
                }
                else
                {
                    item.RemoveAllChildren();
                    item.AppendChild(new Text(normalized) { Space = SpaceProcessingModeValues.Preserve });
                }

                sharedStringsChanged = true;
            }

            if (sharedStringsChanged)
            {
                sharedStrings.Save();
            }
        }

        var sheetData = worksheet.GetFirstChild<SheetData>();
        if (sheetData is null)
        {
            return;
        }

        foreach (var cell in sheetData.Descendants<Cell>())
        {
            if (cell.DataType?.Value != CellValues.InlineString || cell.InlineString is null)
            {
                continue;
            }

            var text = cell.InlineString.InnerText;
            var normalized = Normalize(text);
            if (string.Equals(normalized, text, StringComparison.Ordinal))
            {
                continue;
            }

            cell.InlineString.RemoveAllChildren<Text>();
            cell.InlineString.AppendChild(new Text(normalized) { Space = SpaceProcessingModeValues.Preserve });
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

    private static WeighingSummary ResolveWeighing(TestSessionSummary session)
    {
        // 只使用会话里真实录入（或三次称重流程写入）的称重值，不再用采样流里的电子秤读数回退，
        // 避免未称重时把串口采样值当结果并给出看似有效的 0.00% 吸尘率。
        var hasDustWeight = session.DustWeight > 0f;
        var hasBinEmpty = session.BinEmptyWeight > 0f;
        var hasBinAfter = session.BinAfterWeight > 0f;
        var dustWeight = hasDustWeight ? session.DustWeight : 0f;
        var binEmpty = hasBinEmpty ? session.BinEmptyWeight : 0f;
        var binAfter = hasBinAfter ? session.BinAfterWeight : 0f;
        DustCleaningResult? calculation = null;
        if (hasDustWeight && hasBinEmpty && hasBinAfter)
        {
            calculation = DustCleaningCalculator.Calculate(
                session.TestMode,
                dustWeight,
                binEmpty,
                binAfter,
                session.BrushWidthMillimeters,
                session.CreviceLengthMeters);
        }

        return new WeighingSummary(
            hasDustWeight,
            dustWeight,
            hasBinEmpty,
            binEmpty,
            hasBinAfter,
            binAfter,
            calculation);
    }

    /// <summary>
    /// 工作表写入器：缓存行索引，避免每写一个单元格都线性扫描整张表（明细表行数为 O(N²) 瓶颈所在）。
    /// </summary>
    private sealed class WorksheetWriter
    {
        private readonly Worksheet _worksheet;
        private readonly SheetData _sheetData;
        private readonly SortedList<uint, Row> _rows = new();

        public Worksheet Worksheet => _worksheet;

        public WorksheetWriter(WorksheetPart worksheetPart)
        {
            _worksheet = worksheetPart.Worksheet;
            _sheetData = _worksheet.GetFirstChild<SheetData>() ?? _worksheet.AppendChild(new SheetData());
            foreach (var row in _sheetData.Elements<Row>())
            {
                var rowIndex = row.RowIndex?.Value ?? 0u;
                if (!_rows.ContainsKey(rowIndex))
                {
                    _rows.Add(rowIndex, row);
                }
            }
        }

        public uint? GetCellStyle(string cellReference)
        {
            var rowIndex = GetRowIndex(cellReference);
            if (!_rows.TryGetValue(rowIndex, out var row))
            {
                return null;
            }

            foreach (var cell in row.Elements<Cell>())
            {
                if (string.Equals(cell.CellReference?.Value, cellReference, StringComparison.OrdinalIgnoreCase))
                {
                    return cell.StyleIndex?.Value;
                }
            }

            return null;
        }

        public void SetCellStyle(string cellReference, uint styleIndex)
        {
            var cell = GetOrCreateCell(cellReference);
            cell.StyleIndex = styleIndex;
        }

        public void SetCell(string cellReference, string? value, uint? styleIndex = null, bool asText = false)
        {
            var cell = GetOrCreateCell(cellReference);
            if (styleIndex.HasValue)
            {
                cell.StyleIndex = styleIndex.Value;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                cell.CellValue = null;
                cell.RemoveAllChildren<CellValue>();
                cell.RemoveAllChildren<InlineString>();
                cell.DataType = null;
                return;
            }

            cell.CellValue = new CellValue(value);
            cell.DataType = !asText && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? null
                : CellValues.String;
        }

        /// <summary>显式按文本写入（编号类字段如 "00123"、"1E5" 不会被 Excel 当作数字丢掉前导零或改变显示）。</summary>
        public void SetTextCell(string cellReference, string? value, uint? styleIndex = null) =>
            SetCell(cellReference, value, styleIndex, asText: true);

        /// <summary>
        /// 写入带缓存值的公式单元格（Excel 打开时仍会重算，缓存值保证其他读取器也能看到结果）。
        /// cachedValue 为 null 表示公式结果为空文本（配合 IFERROR(...,"") 使用）。
        /// </summary>
        public void SetFormulaCell(string cellReference, string formula, double? cachedValue)
        {
            var cell = GetOrCreateCell(cellReference);
            cell.CellFormula = new CellFormula(formula);
            if (cachedValue.HasValue)
            {
                cell.CellValue = new CellValue(cachedValue.Value.ToString("R", CultureInfo.InvariantCulture));
                cell.DataType = null;
            }
            else
            {
                cell.CellValue = new CellValue(string.Empty);
                cell.DataType = CellValues.String;
            }
        }

        /// <summary>更新已有公式单元格的缓存结果值，不改变公式本身。</summary>
        public void UpdateCachedValue(string cellReference, double? cachedValue)
        {
            var cell = GetOrCreateCell(cellReference);
            if (cell.CellFormula is null)
            {
                return;
            }

            if (cachedValue.HasValue)
            {
                cell.CellValue = new CellValue(cachedValue.Value.ToString("R", CultureInfo.InvariantCulture));
                cell.DataType = null;
            }
            else
            {
                cell.CellValue = new CellValue(string.Empty);
                cell.DataType = CellValues.String;
            }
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
