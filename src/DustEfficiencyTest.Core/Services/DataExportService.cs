using System.Globalization;
using System.Reflection;
using System.Text;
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
    private const int TemplateSummaryRow = 42;
    private const int TemplateOldLastColumnIndex = 21; // U 列

    // 模板原始数据区每个周期占 4 列：时间 / 位置 / 功率 / 移动阻力
    private const int CycleColumnSpan = 4;
    private const int TemplateFirstColumnIndex = 2; // B 列
    private const int TemplateFirstCycleColumnIndex = TemplateFirstColumnIndex;
    private const int TimeColumnOffset = 0;
    private const int PositionColumnOffset = 1;
    private const int PowerColumnOffset = 2;
    private const int PressureColumnOffset = 3;

    // 模板中时间列的 cellXfs 索引（数字格式 0_）
    private const uint CycleTimeStyleIndex = 47;

    /// <summary>原始数据明细工作表名（Excel 第二张表）。</summary>
    internal const string DetailSheetName = "原始数据明细";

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
        string? templateFilePath = null)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
            CopyTemplateToTarget(filePath, templateFilePath);

            using var document = SpreadsheetDocument.Open(filePath, isEditable: true);
            var workbookPart = document.WorkbookPart ?? throw new InvalidOperationException("Excel 模板工作簿无效。");
            var sheetsElement = workbookPart.Workbook.Sheets
                ?? throw new InvalidOperationException("Excel 模板中未找到工作表。");
            var sheets = sheetsElement.Elements<Sheet>().ToList();
            if (sheets.Count == 0)
            {
                throw new InvalidOperationException("Excel 模板中未找到工作表。");
            }

            var mainSheet = sheets.First();
            var mainWorksheetPart = (WorksheetPart)workbookPart.GetPartById(mainSheet.Id!);
            // 模板主表默认名为「60312测试记录」，改为实际会话名（与 PDF 的页脚/标题一致，也便于在 Excel 中辨认）。
            // 定义名称（如 _xlnm.Print_Area）里也带有旧表名，需要一并替换，否则 Excel/ClosedXML 会报找不到工作表。
            var oldMainSheetName = mainSheet.Name?.Value;
            var mainSheetName = SanitizeSheetName(session.SessionName);
            if (string.Equals(mainSheetName, DetailSheetName, StringComparison.OrdinalIgnoreCase))
            {
                // 主表与会话名相同（极端情况：会话名恰好叫「原始数据明细」）时加后缀，避免与明细表重名
                mainSheetName = SanitizeSheetName(mainSheetName + "_1");
            }

            if (!string.IsNullOrWhiteSpace(mainSheetName) &&
                !string.Equals(oldMainSheetName, mainSheetName, StringComparison.Ordinal))
            {
                mainSheet.Name = mainSheetName;
                RenameSheetReferences(workbookPart, oldMainSheetName, mainSheetName);
            }

            var cycleGroups = BuildCycleGroups(validSamples);
            PrepareAdditionalCycleColumns(mainWorksheetPart.Worksheet, cycleGroups.Count);
            NormalizeTemplateLabels(workbookPart, mainWorksheetPart.Worksheet);
            CleanupTemplateLayout(workbookPart, mainWorksheetPart.Worksheet, cycleGroups.Count);
            var timeColumnStyleIndex = EnsureTimeColumnPrecisionStyle(workbookPart);

            var mainWriter = new WorksheetWriter(mainWorksheetPart);
            FillHeaderArea(mainWriter, session, validSamples, cycleGroups);
            FillCyclesArea(mainWriter, cycleGroups, timeColumnStyleIndex, session.PositionDecimalPlaces, cancellationToken);
            FillResultArea(mainWriter, session, validSamples, cycleGroups);
            ApplyMainSheetLayout(mainWorksheetPart.Worksheet, session, cycleGroups.Count);
            mainWorksheetPart.Worksheet.Save();

            if (sheets.Count >= 2)
            {
                var detailSheet = sheets[1];
                detailSheet.Name = DetailSheetName;
                var detailPart = (WorksheetPart)workbookPart.GetPartById(detailSheet.Id!);
                FillRawDetailsSheet(detailPart, session, validSamples, cancellationToken);
                detailPart.Worksheet.Save();
            }

            UpdateChartRanges(workbookPart, mainSheet.Name?.Value, cycleGroups);
            // 移除模板中多余的空工作表（如残留的 Sheet2），并清理对应部件与关系，保持导出文件整洁
            RemoveUnusedSheets(workbookPart, sheetsElement, mainSheet, sheets);
            FixExtendedFileProperties(document);

            workbookPart.Workbook.Save();
        }, cancellationToken);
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

    /// <summary>
    /// Excel 工作表名最多 31 个字符，且不能包含 \ / ? * [ ] : 等字符或首尾单引号。
    /// </summary>
    internal static string SanitizeSheetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':' };
        var chars = name.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim('\'');
        if (sanitized.Length > 31)
        {
            sanitized = sanitized[..31];
        }

        return sanitized;
    }

    /// <summary>
    /// 重命名工作表后，同步更新工作簿定义名称（打印区域等）以及图表公式中引用旧表名的部分。
    /// </summary>
    private static void RenameSheetReferences(WorkbookPart workbookPart, string? oldName, string newName)
    {
        if (string.IsNullOrWhiteSpace(oldName) ||
            string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return;
        }

        var definedNames = workbookPart.Workbook.DefinedNames;
        if (definedNames is not null)
        {
            foreach (var definedName in definedNames.Elements<DefinedName>())
            {
                var text = definedName.Text;
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                definedName.Text = ReplaceSheetReference(text, oldName, newName);
            }
        }

        foreach (var worksheetPart in workbookPart.WorksheetParts)
        {
            var drawingsPart = worksheetPart.DrawingsPart;
            if (drawingsPart is null)
            {
                continue;
            }

            foreach (var chartPart in drawingsPart.ChartParts)
            {
                if (chartPart.ChartSpace is null)
                {
                    continue;
                }

                foreach (var formula in chartPart.ChartSpace.Descendants<DocumentFormat.OpenXml.Drawing.Charts.Formula>())
                {
                    if (!string.IsNullOrEmpty(formula.Text))
                    {
                        formula.Text = ReplaceSheetReference(formula.Text, oldName, newName);
                    }
                }
            }
        }
    }

    private static string ReplaceSheetReference(string text, string oldName, string newName) =>
        text.Replace($"{oldName}!", $"{newName}!", StringComparison.Ordinal);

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
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var validSamples = samples.Where(s => s.IsInPositionRange).ToList();
            var cycleGroups = BuildCycleGroups(validSamples);
            var header = ResolveHeaderSummary(session, validSamples, cycleGroups);
            var energy = ComputeEnergySummary(session, cycleGroups);
            var weighingTexts = ResolveWeighingTexts(session, validSamples);
            var (dustWeight, binEmpty, binAfter) = ResolveWeighingResults(session, validSamples);
            var calculation = DustCleaningCalculator.Calculate(
                session.TestMode,
                dustWeight,
                binEmpty,
                binAfter,
                session.BrushWidthMillimeters,
                session.CreviceLengthMeters);

            cancellationToken.ThrowIfCancellationRequested();
            var pdfBytes = PdfReportBuilder.Build(
                session,
                validSamples,
                samples.Count,
                header,
                energy,
                weighingTexts,
                calculation,
                GetWeighingTitles(session.TestMode));

            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(filePath, pdfBytes);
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
        var avgPower = samples.Count > 0 ? samples.Average(s => s.Power) : 0f;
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
            .Replace("额定功率 （W）", "额定功率（W）")
            .Replace("测试电压（V） ", "测试电压（V）");

        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable;
        if (sharedStrings is not null)
        {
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

                item.RemoveAllChildren<Text>();
                item.AppendChild(new Text(normalized) { Space = SpaceProcessingModeValues.Preserve });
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

    /// <summary>
    /// 清理模板布局中的瑕疵：
    /// 1) 第 45 行 N45:O45、P45:Q45、R45:S45、T45:U45 是没有内容的空合并区（模板遗留）；
    /// 2) 打印区域只到 U 列，追加周期 6~10 后应覆盖到 AO 列。
    /// </summary>
    private static void CleanupTemplateLayout(WorkbookPart workbookPart, Worksheet worksheet, int cycleCount)
    {
        var mergeCells = worksheet.GetFirstChild<MergeCells>();
        if (mergeCells is not null)
        {
            var emptyRow45Merges = new[] { "N45:O45", "P45:Q45", "R45:S45", "T45:U45" };
            foreach (var merge in mergeCells.Elements<MergeCell>().ToList())
            {
                if (emptyRow45Merges.Contains(merge.Reference?.Value, StringComparer.OrdinalIgnoreCase))
                {
                    mergeCells.RemoveChild(merge);
                }
            }

            mergeCells.SetAttribute(new OpenXmlAttribute(
                string.Empty,
                "count",
                string.Empty,
                mergeCells.Elements<MergeCell>().Count().ToString(CultureInfo.InvariantCulture)));
        }

        var definedNames = workbookPart.Workbook.DefinedNames;
        if (definedNames is null)
        {
            return;
        }

        var maxCycles = Math.Max(TemplateCycleCount, cycleCount);
        var lastColumn = ColumnFromNumber(
            TemplateFirstCycleColumnIndex + maxCycles * CycleColumnSpan - 1);
        foreach (var definedName in definedNames.Elements<DefinedName>())
        {
            if (!string.Equals(definedName.Name?.Value, "_xlnm.Print_Area", StringComparison.OrdinalIgnoreCase) ||
                definedName.LocalSheetId?.Value != 0)
            {
                continue;
            }

            var text = definedName.Text ?? string.Empty;
            var lastExclamation = text.LastIndexOf('!');
            if (lastExclamation < 0)
            {
                continue;
            }

            var range = text[(lastExclamation + 1)..];
            var rangeParts = range.Split(':', 2);
            if (rangeParts.Length != 2)
            {
                continue;
            }

            var endCell = rangeParts[1].Replace("$", string.Empty, StringComparison.Ordinal);
            var endCol = new string(endCell.TakeWhile(char.IsLetter).ToArray());
            var endRow = endCell[endCol.Length..];
            if (endCol.Length >= lastColumn.Length)
            {
                continue;
            }

            definedName.Text = $"{text[..(lastExclamation + 1)]}{rangeParts[0]}:${lastColumn}${endRow}";
        }
    }

    /// <summary>
    /// 图表为「位置 (mm) - 移动阻力 (N)」散点折线图，每个周期一条曲线。
    /// 模板中的图表原本引用的是每个周期的位置列与功率列（C/D、G/H、K/L、O/P、S/T 的第 16~38 行），
    /// 且周期 6~10 的列不在内、行范围也超出实际数据区（16~41 行）。这里：
    /// 1) 把已有 5 个系列的 X 范围改为位置列、Y 范围改为移动阻力列（第 16~41 行）；
    /// 2) 为周期 6~10（若有数据）按同样样式复制并追加 5 个系列，系列名「周期N移动阻力」；
    ///    新系列必须插在 &lt;c:dLbls&gt;/&lt;c:axId&gt; 之前（scatterChart 的子元素顺序为
    ///    ser* → dLbls? → axId → axId，追加到末尾不符合 OOXML schema，Excel 打开会提示修复）；
    /// 3) 实际周期少于 5 时移除多余系列，避免引用空数据；
    /// 4) 10 个周期使用 10 种互不相同的颜色 + 标记，不再每 5 个周期循环；
    /// 5) 坐标轴范围原样写死为 位置 0~700、纵轴 600~2400，会把真实数据裁掉，
    ///    这里改为按实际数据范围取整得到的范围与刻度；
    /// 6) 图例原先覆盖在绘图区右侧（overlay=1，宽 11%）只能放下 5 条，改为底部横排且不覆盖；
    /// 7) 图表标题为「移动阻力曲线」，图表旁文本框由「功率（W）」改为「移动阻力（N）」。
    /// </summary>
    private static void UpdateChartRanges(
        WorkbookPart workbookPart,
        string? sheetName,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups)
    {
        if (string.IsNullOrWhiteSpace(sheetName))
        {
            return;
        }

        var chartPart = workbookPart.WorksheetParts
            .SelectMany(p => p.DrawingsPart?.ChartParts ?? Enumerable.Empty<ChartPart>())
            .FirstOrDefault();
        if (chartPart?.ChartSpace is null)
        {
            return;
        }

        var maxRow = TemplateCycleRowStart + TemplateCycleRowCapacity - 1;
        var seriesCount = Math.Max(0, cycleGroups.Count);
        var scatterChart = chartPart.ChartSpace
            .Descendants<DocumentFormat.OpenXml.Drawing.Charts.ScatterChart>()
            .FirstOrDefault();
        if (scatterChart is null)
        {
            return;
        }

        var seriesElements = scatterChart
            .Elements<DocumentFormat.OpenXml.Drawing.Charts.ScatterChartSeries>()
            .ToList();
        if (seriesElements.Count == 0)
        {
            return;
        }

        var templateSeries = seriesElements.ToList();
        var seriesAnchor = scatterChart
            .Elements()
            .FirstOrDefault(e =>
                e is DocumentFormat.OpenXml.Drawing.Charts.DataLabels or DocumentFormat.OpenXml.Drawing.Charts.AxisId);
        for (var i = 0; i < seriesCount; i++)
        {
            DocumentFormat.OpenXml.Drawing.Charts.ScatterChartSeries series;
            if (i < seriesElements.Count)
            {
                series = seriesElements[i];
            }
            else
            {
                series = (DocumentFormat.OpenXml.Drawing.Charts.ScatterChartSeries)templateSeries[i % templateSeries.Count].CloneNode(true);
                if (seriesAnchor is not null)
                {
                    scatterChart.InsertBefore(series, seriesAnchor);
                }
                else
                {
                    scatterChart.AppendChild(series);
                }
            }

            // 模板中前两个系列的 idx/order 写反（周期1 为 idx=1、周期2 为 idx=0），这里统一为顺序值
            var idxElement = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Index>();
            if (idxElement is not null)
            {
                idxElement.Val = (uint)i;
            }

            var orderElement = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Order>();
            if (orderElement is not null)
            {
                orderElement.Val = (uint)i;
            }

            // 模板前 5 个系列的标题是「周期N功率」，统一改为「周期N移动阻力」（与新增系列一致）
            var seriesText = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.SeriesText>();
            if (seriesText is not null)
            {
                seriesText.Remove();
            }

            var seriesTitle = new DocumentFormat.OpenXml.Drawing.Charts.SeriesText(
                new DocumentFormat.OpenXml.Drawing.Charts.NumericValue($"周期{i + 1}移动阻力"));
            if (orderElement is not null)
            {
                series.InsertAfter(seriesTitle, orderElement);
            }
            else if (idxElement is not null)
            {
                series.InsertAfter(seriesTitle, idxElement);
            }
            else
            {
                series.PrependChild(seriesTitle);
            }

            ApplySeriesStyle(series, i);

            var xFormula = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.XValues>()?.NumberReference?.Formula;
            var yFormula = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.YValues>()?.NumberReference?.Formula;
            if (xFormula is null || yFormula is null)
            {
                continue;
            }

            var posCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + i * CycleColumnSpan + PositionColumnOffset);
            var resistanceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + i * CycleColumnSpan + PressureColumnOffset);
            xFormula.Text = $"{sheetName}!${posCol}${TemplateCycleRowStart}:${posCol}${maxRow}";
            yFormula.Text = $"{sheetName}!${resistanceCol}${TemplateCycleRowStart}:${resistanceCol}${maxRow}";
        }

        for (var i = seriesCount; i < seriesElements.Count; i++)
        {
            seriesElements[i].Remove();
        }

        UpdateChartAxes(chartPart, cycleGroups);
        UpdateChartLegend(chartPart);
        UpdateChartTitle(chartPart);
        UpdateChartAxisLabels(chartPart);
        ApplyChartAxisGridlineColors(chartPart);
        NormalizeChartDataLabels(scatterChart);
    }

    /// <summary>
    /// 模板 scatterChart 的 &lt;c:dLbls&gt; 子元素顺序不符合 CT_DLbls 的 schema 顺序
    /// （showBubbleSize 在最前），Excel 打开时可能提示需要修复。这里按 schema 顺序重排：
    /// showLegendKey → showVal → showCatName → showSerName → showPercent → showBubbleSize。
    /// </summary>
    private static void NormalizeChartDataLabels(
        DocumentFormat.OpenXml.Drawing.Charts.ScatterChart scatterChart)
    {
        var dataLabels = scatterChart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.DataLabels>();
        if (dataLabels is null)
        {
            return;
        }

        var orderedChildren = dataLabels.ChildElements.ToList();
        dataLabels.RemoveAllChildren();
        foreach (var element in orderedChildren
                     .OrderBy(e => GetDataLabelSortOrder(e)))
        {
            dataLabels.AppendChild(element);
        }
    }

    private static int GetDataLabelSortOrder(OpenXmlElement element) => element switch
    {
        DocumentFormat.OpenXml.Drawing.Charts.ShowLegendKey => 0,
        DocumentFormat.OpenXml.Drawing.Charts.ShowValue => 1,
        DocumentFormat.OpenXml.Drawing.Charts.ShowCategoryName => 2,
        DocumentFormat.OpenXml.Drawing.Charts.ShowSeriesName => 3,
        DocumentFormat.OpenXml.Drawing.Charts.ShowPercent => 4,
        DocumentFormat.OpenXml.Drawing.Charts.ShowBubbleSize => 5,
        DocumentFormat.OpenXml.Drawing.Charts.Separator => 6,
        DocumentFormat.OpenXml.Drawing.Charts.ShowLeaderLines => 7,
        DocumentFormat.OpenXml.Drawing.Charts.LeaderLines => 8,
        _ => 9
    };

    /// <summary>
    /// 模板图表的坐标轴主要网格线为粉色（FF99CC），与黑色/彩色曲线混在一起不易分辨，
    /// 这里统一改为浅灰色网格线，并去掉图表外框的白色描边之外不做其他改动。
    /// 同时把坐标轴刻度文字由 12pt 加粗缩小为 9pt，10 个周期时图面更清爽。
    /// </summary>
    private static void ApplyChartAxisGridlineColors(ChartPart chartPart)
    {
        if (chartPart.ChartSpace is null)
        {
            return;
        }

        foreach (var valueAxis in chartPart.ChartSpace.Descendants<DocumentFormat.OpenXml.Drawing.Charts.ValueAxis>())
        {
            var gridlines = valueAxis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.MajorGridlines>();
            var outline = gridlines?.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.ChartShapeProperties>()
                ?.GetFirstChild<DocumentFormat.OpenXml.Drawing.Outline>();
            var color = outline?.GetFirstChild<DocumentFormat.OpenXml.Drawing.SolidFill>()
                ?.GetFirstChild<DocumentFormat.OpenXml.Drawing.RgbColorModelHex>();
            if (color is not null)
            {
                color.Val = "D9D9D9";
                if (outline is not null)
                {
                    outline.Width = 6350;
                }
            }

            var defRPr = valueAxis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.TextProperties>()?
                .Descendants<DocumentFormat.OpenXml.Drawing.DefaultRunProperties>()
                .FirstOrDefault();
            if (defRPr is not null)
            {
                defRPr.FontSize = 900;
                defRPr.Bold = false;
            }
        }

        var legendDefRPr = chartPart.ChartSpace
            .Descendants<DocumentFormat.OpenXml.Drawing.Charts.Legend>()
            .FirstOrDefault()?
            .Descendants<DocumentFormat.OpenXml.Drawing.DefaultRunProperties>()
            .FirstOrDefault();
        if (legendDefRPr is not null)
        {
            legendDefRPr.FontSize = 900;
        }
    }

    /// <summary>
    /// 图表系列颜色与标记：10 个周期使用 10 种互不相同的颜色，标记按 6 种形状循环。
    /// 原模板只有 5 套颜色/标记，周期 6~10 克隆自周期 1~5 后与周期 1~5 完全一样，图例无法区分。
    /// </summary>
    private static readonly string[] ChartSeriesColors =
    {
        "000000", // 黑
        "0000FF", // 蓝
        "E6A700", // 金黄（原纯黄在白色背景上几乎不可见）
        "00A0A0", // 青
        "800080", // 紫
        "E53935", // 红
        "2E7D32", // 绿
        "FF6F00", // 橙
        "6A1B9A", // 深紫
        "8D6E63"  // 棕
    };

    private static readonly DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues[] ChartMarkerStyles =
    {
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.Square,
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.Diamond,
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.Triangle,
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.X,
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.Star,
        DocumentFormat.OpenXml.Drawing.Charts.MarkerStyleValues.Circle
    };

    private static void ApplySeriesStyle(
        DocumentFormat.OpenXml.Drawing.Charts.ScatterChartSeries series,
        int seriesIndex)
    {
        var color = ChartSeriesColors[seriesIndex % ChartSeriesColors.Length];
        var markerStyle = ChartMarkerStyles[seriesIndex % ChartMarkerStyles.Length];

        // 折线颜色
        var shapeProperties = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.ChartShapeProperties>();
        if (shapeProperties is not null)
        {
            var outline = shapeProperties.GetFirstChild<DocumentFormat.OpenXml.Drawing.Outline>();
            if (outline is null)
            {
                outline = new DocumentFormat.OpenXml.Drawing.Outline();
                shapeProperties.AppendChild(outline);
            }

            outline.RemoveAllChildren();
            outline.Width = 12700;
            outline.AppendChild(new DocumentFormat.OpenXml.Drawing.SolidFill(
                new DocumentFormat.OpenXml.Drawing.RgbColorModelHex { Val = color }));
            outline.AppendChild(new DocumentFormat.OpenXml.Drawing.PresetDash
            {
                Val = DocumentFormat.OpenXml.Drawing.PresetLineDashValues.Solid
            });
        }

        // 标记形状与颜色
        var marker = series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Marker>();
        if (marker is null)
        {
            marker = new DocumentFormat.OpenXml.Drawing.Charts.Marker();
            var anchor = (DocumentFormat.OpenXml.OpenXmlElement?)shapeProperties
                ?? (DocumentFormat.OpenXml.OpenXmlElement?)series.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.SeriesText>();
            if (anchor is not null)
            {
                series.InsertAfter(marker, anchor);
            }
            else
            {
                series.PrependChild(marker);
            }
        }

        marker.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.Symbol>();
        marker.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.Size>();
        marker.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.ChartShapeProperties>();

        marker.AppendChild(new DocumentFormat.OpenXml.Drawing.Charts.Symbol { Val = markerStyle });
        marker.AppendChild(new DocumentFormat.OpenXml.Drawing.Charts.Size { Val = 5 });

        var markerShape = new DocumentFormat.OpenXml.Drawing.Charts.ChartShapeProperties();
        markerShape.AppendChild(new DocumentFormat.OpenXml.Drawing.PresetGeometry
        {
            Preset = DocumentFormat.OpenXml.Drawing.ShapeTypeValues.Rectangle
        });
        markerShape.AppendChild(new DocumentFormat.OpenXml.Drawing.SolidFill(
            new DocumentFormat.OpenXml.Drawing.RgbColorModelHex { Val = color }));
        markerShape.AppendChild(new DocumentFormat.OpenXml.Drawing.Outline(
            new DocumentFormat.OpenXml.Drawing.SolidFill(
                new DocumentFormat.OpenXml.Drawing.RgbColorModelHex { Val = color })));
        marker.AppendChild(markerShape);
    }

    /// <summary>
    /// 图例原先 overlay=1 且手工布局在右侧 88.8% 处、宽 11%、高 31%，只能放下约 5 条，
    /// 10 个周期时图例互相重叠/截断。改为底部横排、非覆盖，由 Excel 自动布局。
    /// </summary>
    private static void UpdateChartLegend(ChartPart chartPart)
    {
        var chart = chartPart.ChartSpace?.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Chart>();
        if (chart is null)
        {
            return;
        }

        var legend = chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Legend>();
        if (legend is null)
        {
            legend = new DocumentFormat.OpenXml.Drawing.Charts.Legend();
            var anchor = chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.PlotVisibleOnly>()
                ?? (DocumentFormat.OpenXml.OpenXmlElement?)chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.DisplayBlanksAs>();
            if (anchor is not null)
            {
                chart.InsertBefore(legend, anchor);
            }
            else
            {
                chart.AppendChild(legend);
            }
        }

        legend.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.Layout>();
        legend.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.LegendPosition>();
        legend.RemoveAllChildren<DocumentFormat.OpenXml.Drawing.Charts.Overlay>();

        var position = new DocumentFormat.OpenXml.Drawing.Charts.LegendPosition
        {
            Val = DocumentFormat.OpenXml.Drawing.Charts.LegendPositionValues.Bottom
        };
        legend.PrependChild(position);
        // CT_Legend 的子元素顺序：legendPos?
        // , legendEntry*, layout?
        // , overlay?
        // , spPr?
        // , txPr?
        // , extLst?
        // overlay 必须位于 txPr 之前
        var overlay = new DocumentFormat.OpenXml.Drawing.Charts.Overlay { Val = false };
        var textProperties = legend.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.TextProperties>();
        if (textProperties is not null)
        {
            legend.InsertBefore(overlay, textProperties);
        }
        else
        {
            legend.AppendChild(overlay);
        }
    }

    /// <summary>为图表添加标题「移动阻力曲线」（模板图表无标题）。</summary>
    private static void UpdateChartTitle(ChartPart chartPart)
    {
        var chart = chartPart.ChartSpace?.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Chart>();
        if (chart is null)
        {
            return;
        }

        const string titleText = "移动阻力曲线";
        var title = chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Title>();
        if (title is null)
        {
            title = new DocumentFormat.OpenXml.Drawing.Charts.Title();
            // chart 的子元素顺序：title? → autoTitleDeleted? → pivotFormats? → view3D? → floor? → sideWall? → backWall? → plotArea，标题必须在 plotArea 之前
            var plotArea = chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.PlotArea>();
            if (plotArea is not null)
            {
                chart.InsertBefore(title, plotArea);
            }
            else
            {
                chart.PrependChild(title);
            }
        }

        title.RemoveAllChildren();
        var chartText = new DocumentFormat.OpenXml.Drawing.Charts.ChartText();
        var richText = new DocumentFormat.OpenXml.Drawing.Charts.RichText();
        var paragraph = new DocumentFormat.OpenXml.Drawing.Paragraph();
        var paragraphProperties = new DocumentFormat.OpenXml.Drawing.ParagraphProperties(
            new DocumentFormat.OpenXml.Drawing.DefaultRunProperties
            {
                FontSize = 1200,
                Bold = true
            });
        paragraph.AppendChild(paragraphProperties);
        var run = new DocumentFormat.OpenXml.Drawing.Run();
        run.AppendChild(new DocumentFormat.OpenXml.Drawing.RunProperties
        {
            Language = "zh-CN",
            FontSize = 1200,
            Bold = true
        });
        run.AppendChild(new DocumentFormat.OpenXml.Drawing.Text(titleText));
        paragraph.AppendChild(run);
        richText.AppendChild(new DocumentFormat.OpenXml.Drawing.BodyProperties());
        richText.AppendChild(new DocumentFormat.OpenXml.Drawing.ListStyle());
        richText.AppendChild(paragraph);
        chartText.AppendChild(richText);
        title.AppendChild(chartText);
        title.AppendChild(new DocumentFormat.OpenXml.Drawing.Charts.Overlay { Val = false });

        var autoTitleDeleted = chart.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.AutoTitleDeleted>();
        if (autoTitleDeleted is null)
        {
            autoTitleDeleted = new DocumentFormat.OpenXml.Drawing.Charts.AutoTitleDeleted();
            chart.InsertAfter(autoTitleDeleted, title);
        }

        autoTitleDeleted.Val = false;
    }

    /// <summary>
    /// 按实际数据更新图表坐标轴范围：
    /// 横轴（位置，底部）取数据的最小~最大值，纵轴（移动阻力，左侧）取 0~最大值，
    /// 并重新计算主要刻度间距（模板中写死的 0~700 / 600~2400 会裁掉或用不到大部分区域）。
    /// </summary>
    private static void UpdateChartAxes(
        ChartPart chartPart,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycles)
    {
        if (cycles.Count == 0)
        {
            return;
        }

        var positions = cycles.SelectMany(c => c.CurvePoints.Select(p => (double)p.Distance)).ToList();
        var resistances = cycles.SelectMany(c => c.CurvePoints.Select(p => (double)p.Pressure)).ToList();
        if (positions.Count == 0)
        {
            return;
        }

        var (xMin, xMax, xStep) = ComputeAxisRange(positions.Min(), positions.Max(), targetTicks: 8);
        var (yMin, yMax, yStep) = ComputeAxisRange(
            Math.Min(0, resistances.Min()),
            Math.Max(0, resistances.Max()),
            targetTicks: 6);

        var valueAxes = chartPart.ChartSpace
            .Descendants<DocumentFormat.OpenXml.Drawing.Charts.ValueAxis>()
            .ToList();
        foreach (var axis in valueAxes)
        {
            var position = axis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.AxisPosition>()?.Val?.Value;
            var isHorizontal = position == DocumentFormat.OpenXml.Drawing.Charts.AxisPositionValues.Bottom
                || position == DocumentFormat.OpenXml.Drawing.Charts.AxisPositionValues.Top;
            var min = isHorizontal ? xMin : yMin;
            var max = isHorizontal ? xMax : yMax;
            var step = isHorizontal ? xStep : yStep;

            var scaling = axis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.Scaling>();
            if (scaling is not null)
            {
                var maxElement = scaling.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.MaxAxisValue>();
                if (maxElement is not null)
                {
                    maxElement.Val = max;
                }

                var minElement = scaling.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.MinAxisValue>();
                if (minElement is not null)
                {
                    minElement.Val = min;
                }
            }

            var majorUnit = axis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.MajorUnit>();
            if (majorUnit is not null)
            {
                majorUnit.Val = step;
            }

            var minorUnit = axis.GetFirstChild<DocumentFormat.OpenXml.Drawing.Charts.MinorUnit>();
            if (minorUnit is not null)
            {
                minorUnit.Val = step / 5d;
            }
        }
    }

    /// <summary>
    /// 模板图表旁的纵轴说明文字是「功率（W）」，改为「移动阻力（N）」。
    /// 文字位于 drawing 的文本框（xdr:sp），且被拆成多个 run（如「功率（」+「W」+「）」），
    /// 这里按段落拼接后的完整文本重写第一个 run，其余 run 清空。
    /// </summary>
    private static void UpdateChartAxisLabels(ChartPart chartPart)
    {
        var drawingPart = chartPart.GetParentParts().OfType<DrawingsPart>().FirstOrDefault();
        if (drawingPart?.WorksheetDrawing is null)
        {
            return;
        }

        foreach (var paragraph in drawingPart.WorksheetDrawing.Descendants<DocumentFormat.OpenXml.Drawing.Paragraph>())
        {
            var runs = paragraph.Elements<DocumentFormat.OpenXml.Drawing.Run>().ToList();
            if (runs.Count == 0)
            {
                continue;
            }

            var combined = string.Concat(runs.Select(r => r.Text?.Text ?? string.Empty));
            if (combined.Length == 0)
            {
                continue;
            }

            var replaced = combined
                .Replace("功率（W）", "移动阻力（N）")
                .Replace("功率(W)", "移动阻力(N)")
                .Replace("功率（", "移动阻力（")
                .Replace("功率(", "移动阻力(")
                .Replace("W）", "N）")
                .Replace("W)", "N)");
            if (string.Equals(replaced, combined, StringComparison.Ordinal))
            {
                continue;
            }

            runs[0].Text = new DocumentFormat.OpenXml.Drawing.Text(replaced);
            for (var i = 1; i < runs.Count; i++)
            {
                runs[i].Text = new DocumentFormat.OpenXml.Drawing.Text(string.Empty);
            }
        }
    }

    /// <summary>按数据范围计算“整齐”的坐标轴范围与刻度步长。</summary>
    private static (double Min, double Max, double Step) ComputeAxisRange(double dataMin, double dataMax, int targetTicks)
    {
        if (Math.Abs(dataMax - dataMin) < 1e-9)
        {
            dataMax = dataMin + 1;
        }

        var roughStep = (dataMax - dataMin) / Math.Max(1, targetTicks);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var normalized = roughStep / magnitude;
        double niceNormalized;
        if (normalized <= 1)
        {
            niceNormalized = 1;
        }
        else if (normalized <= 2)
        {
            niceNormalized = 2;
        }
        else if (normalized <= 2.5)
        {
            niceNormalized = 2.5;
        }
        else if (normalized <= 5)
        {
            niceNormalized = 5;
        }
        else
        {
            niceNormalized = 10;
        }

        var step = niceNormalized * magnitude;
        var min = Math.Floor(dataMin / step) * step;
        var max = Math.Ceiling(dataMax / step) * step;
        if (max <= min)
        {
            max = min + step;
        }

        return (min, max, step);
    }

    /// <summary>
    /// 模板只定义了周期 1~5（B~U 列）的格式与列宽；周期 6~10（V~AO 列）在模板里既没有合并、
    /// 对齐、边框、数字格式，也没有列宽。这里按周期 1~5 的样式补齐这些列，
    /// 并让每周期的时间列 / 数值列与周期 1 的列格式一致。
    /// </summary>
    private static void PrepareAdditionalCycleColumns(Worksheet worksheet, int cycleCount)
    {
        if (cycleCount <= 5)
        {
            return;
        }

        var columns = worksheet.GetFirstChild<Columns>();
        if (columns is not null)
        {
            // 模板最后一段 <col min="22" max="257" style="1" width="8"/> 过窄（8 字符），
            // 追加周期（V~AO，列 22~41）与周期 1~5 一样用 10.75 宽度，其余列保持 8。
            var tailCols = columns.Elements<Column>()
                .Where(c => c.Min?.Value == TemplateOldLastColumnIndex + 1 && c.Max?.Value >= TemplateOldLastColumnIndex + 1)
                .ToList();
            if (tailCols.Count > 0)
            {
                var tail = tailCols[^1];
                var tailMax = tail.Max!.Value;
                var newMax = TemplateFirstCycleColumnIndex + Math.Max(TemplateCycleCount, cycleCount) * CycleColumnSpan - 1;
                if (tailMax > newMax)
                {
                    var remainder = new Column
                    {
                        Min = (uint)(newMax + 1),
                        Max = tailMax,
                        Width = tail.Width?.Value ?? 8,
                        Style = 1,
                        CustomWidth = true
                    };
                    columns.InsertAfter(remainder, tail);
                }

                tail.Max = (uint)newMax;
                tail.Width = 10.75;
                tail.Style = 2;
                tail.CustomWidth = true;
            }
        }

        var mergeCells = worksheet.GetFirstChild<MergeCells>();
        if (mergeCells is null)
        {
            return;
        }

        for (var j = TemplateCycleCount; j < cycleCount; j++)
        {
            var firstCol = TemplateFirstCycleColumnIndex + j * CycleColumnSpan;
            var lastCol = firstCol + CycleColumnSpan - 1;
            var refName = $"{ColumnFromNumber(firstCol)}13:{ColumnFromNumber(lastCol)}13";
            var exists = mergeCells.Elements<MergeCell>()
                .Any(m => string.Equals(m.Reference?.Value, refName, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                mergeCells.Append(new MergeCell { Reference = refName });
            }
        }

        mergeCells.Count = (uint)mergeCells.Elements<MergeCell>().Count();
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
        var header = ResolveHeaderSummary(session, samples, cycleGroups);

        var values = new Dictionary<string, string>
        {
            ["R2"] = session.SessionName,
            ["R3"] = "—",
            ["R4"] = "实验室",
            ["R5"] = GetTestModeDisplayName(session.TestMode),
            ["R6"] = "OP001",
            ["D8"] = "吸灰器吸灰能力测试",
            ["H8"] = PositionValueFormat.Format(header.AshSpreadStart, header.AshSpreadDecimalPlaces),
            ["L8"] = PositionValueFormat.Format(header.AshSpreadLength, header.AshSpreadDecimalPlaces),
            ["P8"] = header.AshSpreadCount.ToString(CultureInfo.InvariantCulture),
            ["T8"] = PositionValueFormat.Format(header.AshPressStart, header.AshPressDecimalPlaces),
            ["D9"] = PositionValueFormat.Format(header.AshPressLength, header.AshPressDecimalPlaces),
            ["H9"] = header.AshPressCount.ToString(CultureInfo.InvariantCulture),
            ["L9"] = PositionValueFormat.Format(header.StartPosition, session.PositionDecimalPlaces),
            ["P9"] = PositionValueFormat.Format(header.Length, session.PositionDecimalPlaces),
            ["T9"] = header.VacuumCount.ToString(CultureInfo.InvariantCulture),
            ["D11"] = (header.AverageVoltage > 0 ? header.AverageVoltage : 220f).ToString("F2", CultureInfo.InvariantCulture),
            ["H11"] = "50",
            ["L11"] = header.MaxPower.ToString("F2", CultureInfo.InvariantCulture),
            ["P11"] = header.AveragePower.ToString("F2", CultureInfo.InvariantCulture),
            ["T11"] = header.LatestVoltage.ToString("F2", CultureInfo.InvariantCulture)
        };

        foreach (var pair in values)
        {
            writer.SetCell(pair.Key, pair.Value);
        }
    }

    private static void FillCyclesArea(
        WorksheetWriter writer,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        uint timeColumnStyleIndex,
        int positionDecimalPlaces,
        CancellationToken cancellationToken)
    {
        var columnsToRender = Math.Max(TemplateCycleCount, cycleGroups.Count);
        ApplyExtraCycleRowStyles(writer, cycleGroups.Count, timeColumnStyleIndex);

        for (var j = 0; j < columnsToRender; j++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var timeCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + TimeColumnOffset);
            var posCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PositionColumnOffset);
            var powerCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PowerColumnOffset);
            var pullCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PressureColumnOffset);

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
                    // 时间保留 1 位小数，与「原始数据明细」的「本次相对时间 (ms)」精度一致（原 F0 会取整）
                    writer.SetCell($"{timeCol}{row}", pt.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture));
                    writer.SetCell($"{posCol}{row}", PositionValueFormat.Format(pt.Distance, positionDecimalPlaces));
                    writer.SetCell($"{powerCol}{row}", pt.Power.ToString("F2", CultureInfo.InvariantCulture));
                    writer.SetCell($"{pullCol}{row}", pt.Pressure.ToString("F2", CultureInfo.InvariantCulture));
                }
                else
                {
                    // 没有数据时清空整行（包括时间列）：模板的周期 4/5 与第 36~41 行原本带有示例数据，
                    // 只清位置/功率会残留旧的时间值。
                    writer.SetCell($"{timeCol}{row}", null);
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
        var energy = ComputeEnergySummary(session, cycleGroups);
        for (var i = 0; i < 5; i++)
        {
            if (i < cycleGroups.Count && cycleGroups[i].AllPoints.Count > 0)
            {
                writer.SetCell(durationCells[i], energy.Cycles[i].DurationSeconds.ToString("F1", CultureInfo.InvariantCulture));
                writer.SetCell(avgPowerCells[i], energy.Cycles[i].AveragePower.ToString("F2", CultureInfo.InvariantCulture));
            }
            else
            {
                writer.SetCell(durationCells[i], "0.0");
                writer.SetCell(avgPowerCells[i], "0.00");
            }
        }

        writer.SetCell("D45", energy.TotalDurationSeconds.ToString("F1", CultureInfo.InvariantCulture));
        writer.SetCell("H45", energy.OverallAveragePower.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell(
            "L45",
            energy.UnitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture));

        // 周期数超过 5 时，模板只有「累计时间1~5 / 平均功率1~5」五组位置，
        // 在右侧空白区（V43:AO43）加一条说明，避免误以为总计只统计了前 5 个周期。
        if (cycleGroups.Count > TemplateCycleCount && writer.Worksheet is { } worksheet)
        {
            const string note =
                "注：累计时间1~5 / 平均功率1~5 仅列前 5 个周期；吸灰总时间、平均功率、平均单位能耗按全部周期计算。";
            var mergeCells = worksheet.GetFirstChild<MergeCells>();
            if (mergeCells is not null)
            {
                const string noteMergeRef = "V43:AO43";
                if (!mergeCells.Elements<MergeCell>()
                        .Any(m => string.Equals(m.Reference?.Value, noteMergeRef, StringComparison.OrdinalIgnoreCase)))
                {
                    mergeCells.Append(new MergeCell { Reference = noteMergeRef });
                    mergeCells.Count = (uint)mergeCells.Elements<MergeCell>().Count();
                }
            }

            writer.SetCell("V43", note);

            var noteMergeRef44 = "V44:AO44";
            if (mergeCells is not null &&
                !mergeCells.Elements<MergeCell>()
                    .Any(m => string.Equals(m.Reference?.Value, noteMergeRef44, StringComparison.OrdinalIgnoreCase)))
            {
                mergeCells.Append(new MergeCell { Reference = noteMergeRef44 });
                mergeCells.Count = (uint)mergeCells.Elements<MergeCell>().Count();
            }

            writer.SetCell("V44", $"共 {cycleGroups.Count} 个周期；各周期全部采样点见「原始数据明细」工作表。");
        }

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
    private static (
        string SectionTitle,
        string Step1Title,
        string Step2Title,
        string Step3Title,
        string AbilityTitle) GetWeighingTitles(TestMode mode) => mode switch
    {
        TestMode.FloorCrevice => (
            "地板缝吸灰能力：",
            "板条净重（g）",
            "板条和灰总重（g）",
            "吸灰后板条重量（g）",
            "除尘能力（%）"),
        TestMode.HardFloor => (
            "硬地板吸灰能力：",
            "施加灰尘重量（g）",
            "干布净重（g）",
            "擦拭后干布重（g）",
            "吸灰率（%）"),
        _ => (
            "地毯吸灰能力：",
            "施加灰尘重量（g）",
            "尘桶净重（g）",
            "吸灰后尘桶重量（g）",
            "吸灰率（%）")
    };

    /// <summary>把三次称重结果格式化为文本（F2，固定小数位）。</summary>
    private static string[] ResolveWeighingTexts(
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

    /// <summary>
    /// 主表打印/浏览布局收尾：
    /// 1) 冻结第 16 行以上的表头区（数据区从第 16 行开始，滚动时保持标题、程序信息、电参数和周期表头可见）；
    /// 2) 打印标题行固定为第 1~15 行，跨页时重复表头；打印页脚居中显示「表名 · 第 X 页 / 共 Y 页」；
    /// 3) 图表区（第 48 行起）在模板中沿用 24.95 的行高，改为紧凑行高，减少图表上下空白；
    /// 4) 打印设置：A4 纵向、按宽度缩放到 1 页、水平居中。
    /// </summary>
    private static void ApplyMainSheetLayout(Worksheet worksheet, TestSessionSummary session, int cycleCount)
    {
        // 1) 冻结窗格：A16 以上冻结（前 15 行）
        var sheetViews = worksheet.GetFirstChild<SheetViews>();
        if (sheetViews is null)
        {
            sheetViews = new SheetViews();
            var anchor = worksheet.GetFirstChild<SheetFormatProperties>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<Columns>()
                ?? worksheet.GetFirstChild<SheetData>();
            if (anchor is not null)
            {
                worksheet.InsertBefore(sheetViews, anchor);
            }
            else
            {
                worksheet.PrependChild(sheetViews);
            }
        }

        var sheetView = sheetViews.GetFirstChild<SheetView>();
        if (sheetView is null)
        {
            sheetView = new SheetView { WorkbookViewId = 0u };
            sheetViews.AppendChild(sheetView);
        }

        sheetView.RemoveAllChildren<Pane>();
        // 关闭网格线：报表类工作表有完整边框，网格线会干扰阅读
        sheetView.ShowGridLines = false;
        var pane = new Pane
        {
            VerticalSplit = (double)(TemplateCycleRowStart - 1),
            TopLeftCell = $"A{TemplateCycleRowStart}",
            ActivePane = PaneValues.BottomLeft,
            State = PaneStateValues.Frozen
        };
        sheetView.PrependChild(pane);

        // 2) 打印标题行（第 1~15 行，即周期表头所在行）与页眉页脚
        var workbookPart = worksheet.WorksheetPart?.GetParentParts().OfType<WorkbookPart>().FirstOrDefault();
        EnsurePrintTitleRows(workbookPart, session.SessionName, TemplateCycleRowStart - 1);

        var headerFooter = worksheet.GetFirstChild<HeaderFooter>();
        if (headerFooter is null)
        {
            headerFooter = new HeaderFooter();
            var anchor = worksheet.GetFirstChild<PageSetup>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<PageMargins>();
            if (anchor is not null)
            {
                worksheet.InsertAfter(headerFooter, anchor);
            }
            else
            {
                worksheet.AppendChild(headerFooter);
            }
        }

        headerFooter.OddFooter = new OddFooter(
            $"&C&8{SanitizeHeaderFooterText(session.SessionName)}     第 &P 页 / 共 &N 页");
        headerFooter.ScaleWithDoc = true;
        headerFooter.AlignWithMargins = false;

        // 3) 图表区行高收紧（模板默认 24.95，图表在第 48~69 行左右，过高的行会把图表拉得很长）
        var sheetData = worksheet.GetFirstChild<SheetData>();
        if (sheetData is not null)
        {
            const double chartAreaRowHeight = 15.0;
            foreach (var row in sheetData.Elements<Row>())
            {
                var rowIndex = row.RowIndex?.Value ?? 0u;
                if (rowIndex >= 48)
                {
                    row.Height = chartAreaRowHeight;
                    row.CustomHeight = true;
                }
            }
        }

        // 4) 打印设置：A4 纵向、按宽度缩放到 1 页、水平居中
        var pageSetup = worksheet.GetFirstChild<PageSetup>();
        if (pageSetup is not null)
        {
            pageSetup.Orientation = OrientationValues.Portrait;
            pageSetup.FitToWidth = 1u;
            pageSetup.FitToHeight = 1u;
        }

        var printOptions = worksheet.GetFirstChild<PrintOptions>();
        if (printOptions is null)
        {
            printOptions = new PrintOptions();
            var anchor = (OpenXmlElement?)worksheet.GetFirstChild<PageMargins>()
                ?? (OpenXmlElement?)pageSetup;
            if (anchor is not null)
            {
                worksheet.InsertBefore(printOptions, anchor);
            }
            else
            {
                worksheet.AppendChild(printOptions);
            }
        }

        printOptions.HorizontalCentered = true;
    }

    private static string SanitizeHeaderFooterText(string? text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("&", "&&", StringComparison.Ordinal)
                .Replace("<", string.Empty, StringComparison.Ordinal)
                .Replace(">", string.Empty, StringComparison.Ordinal);

    /// <summary>写入工作簿的 _xlnm.Print_Titles 定义名称（按工作表名定位 localSheetId）。</summary>
    private static void EnsurePrintTitleRows(WorkbookPart? workbookPart, string? sheetName, int lastTitleRow)
    {
        if (workbookPart?.Workbook is null || string.IsNullOrWhiteSpace(sheetName) || lastTitleRow <= 0)
        {
            return;
        }

        var sheets = workbookPart.Workbook.Sheets?.Elements<Sheet>().ToList();
        if (sheets is null)
        {
            return;
        }

        var sheetIndex = sheets.FindIndex(s => string.Equals(s.Name?.Value, sheetName, StringComparison.Ordinal));
        if (sheetIndex < 0)
        {
            return;
        }

        var definedNames = workbookPart.Workbook.DefinedNames;
        if (definedNames is null)
        {
            definedNames = new DefinedNames();
            // definedNames 必须位于 sheets 之后、calcPr 之前
            var calcPr = workbookPart.Workbook.GetFirstChild<CalculationProperties>();
            if (calcPr is not null)
            {
                workbookPart.Workbook.InsertBefore(definedNames, calcPr);
            }
            else
            {
                workbookPart.Workbook.AppendChild(definedNames);
            }
        }

        var escapedName = sheetName.Contains(' ', StringComparison.Ordinal) || sheetName.Contains('\'', StringComparison.Ordinal)
            ? $"'{sheetName.Replace("'", "''", StringComparison.Ordinal)}'"
            : sheetName;
        var printTitles = definedNames.Elements<DefinedName>()
            .FirstOrDefault(d => string.Equals(d.Name?.Value, "_xlnm.Print_Titles", StringComparison.OrdinalIgnoreCase) &&
                                  d.LocalSheetId?.Value == (uint)sheetIndex);
        if (printTitles is null)
        {
            printTitles = new DefinedName
            {
                Name = "_xlnm.Print_Titles",
                LocalSheetId = (uint)sheetIndex
            };
            definedNames.AppendChild(printTitles);
        }

        printTitles.Text = $"{escapedName}!$1:${lastTitleRow}";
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
            "周期",
            "采集次数",
            "采集时间",
            "本次相对时间 (ms)",
            $"触发 ({session.TriggerAddress})",
            $"距离 ({session.DistanceAddress})",
            $"起始位置 ({session.StartPositionAddress})",
            $"结束位置 ({session.EndPositionAddress})",
            "曲线有效",
            $"移动阻力 ({session.PressureAddress})",
            $"电压 ({session.VoltageAddress})",
            $"电流 ({session.CurrentAddress})",
            $"功率 ({session.PowerAddress})",
            "电子秤 (串口)",
            step1Title,
            step2Title,
            step3Title
        };

        // 明细表样式：表头加粗、浅灰底、细边框；数据区细边框并居中对齐
        var workbookPart = worksheetPart.GetParentParts().OfType<WorkbookPart>().FirstOrDefault()
            ?? throw new InvalidOperationException("Excel 明细表未关联工作簿。");
        var headerStyleIndex = ResolveDetailStyleIndex(workbookPart, isHeader: true);
        var bodyStyleIndex = ResolveDetailStyleIndex(workbookPart, isHeader: false);
        var dateTimeStyleIndex = ResolveDetailStyleIndex(workbookPart, isHeader: false, numberFormatCode: "yyyy-mm-dd hh:mm:ss.000");
        var twoDecimalStyleIndex = ResolveDetailStyleIndex(workbookPart, isHeader: false, numberFormatCode: "0.00");
        for (var col = 0; col < headers.Length; col++)
        {
            writer.SetCell($"{ColumnFromNumber(col + 1)}1", headers[col], headerStyleIndex);
        }

        writer.EnsureColumns(1, headers.Length);
        for (var i = 0; i < samples.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = i + 2;
            var s = samples[i];
            writer.SetCell($"A{row}", s.CycleNumber.ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"B{row}", s.CycleNumber.ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            // 采集时间写成真正的日期时间数值（带 yyyy-mm-dd hh:mm:ss.000 格式），可排序/筛选/计算，而不是文本
            writer.SetDateTimeCell($"C{row}", s.Timestamp, dateTimeStyleIndex);
            writer.SetCell($"D{row}", s.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"E{row}", s.TriggerValue.ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"F{row}", PositionValueFormat.Format(s.Distance, session.PositionDecimalPlaces), bodyStyleIndex);
            writer.SetCell($"G{row}", PositionValueFormat.Format(s.StartPosition, session.PositionDecimalPlaces), bodyStyleIndex);
            writer.SetCell($"H{row}", PositionValueFormat.Format(s.EndPosition, session.PositionDecimalPlaces), bodyStyleIndex);
            writer.SetCell($"I{row}", s.IsInPositionRange ? "是" : "否", bodyStyleIndex);
            writer.SetCell($"J{row}", Math.Round(s.Pressure, 4).ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"K{row}", Math.Round(s.Voltage, 4).ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"L{row}", Math.Round(s.Current, 4).ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"M{row}", Math.Round(s.Power, 4).ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            writer.SetCell($"N{row}", Math.Round(s.ScaleWeight, 4).ToString(CultureInfo.InvariantCulture), bodyStyleIndex);
            // 三次称重结果：写成数值并固定 2 位小数显示（407.8 显示为 407.80），便于后续在 Excel 中计算
            writer.SetCell($"O{row}", weighingTexts[0], twoDecimalStyleIndex);
            writer.SetCell($"P{row}", weighingTexts[1], twoDecimalStyleIndex);
            writer.SetCell($"Q{row}", weighingTexts[2], twoDecimalStyleIndex);
        }

        // 明细表布局：冻结表头、表头自动筛选、表头行高、打印设置
        var worksheet = worksheetPart.Worksheet;
        var sheetViews = worksheet.GetFirstChild<SheetViews>();
        var sheetView = sheetViews?.GetFirstChild<SheetView>();
        if (sheetView is not null)
        {
            sheetView.RemoveAllChildren<Pane>();
            sheetView.PrependChild(new Pane
            {
                VerticalSplit = 1d,
                TopLeftCell = "A2",
                ActivePane = PaneValues.BottomLeft,
                State = PaneStateValues.Frozen
            });
            sheetView.ShowGridLines = false;
            var selection = sheetView.GetFirstChild<Selection>();
            if (selection is not null)
            {
                selection.ActiveCell = "A2";
                selection.SequenceOfReferences = new ListValue<StringValue> { InnerText = "A2" };
            }
        }

        var autoFilter = worksheet.GetFirstChild<AutoFilter>();
        if (autoFilter is null)
        {
            autoFilter = new AutoFilter
            {
                Reference = $"A1:{ColumnFromNumber(headers.Length)}{Math.Max(1, samples.Count + 1)}"
            };
            // AutoFilter 必须位于 sheetData 之后、mergeCells/printOptions 之前
            var anchor = (OpenXmlElement?)worksheet.GetFirstChild<MergeCells>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<ConditionalFormatting>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<PrintOptions>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<PageMargins>()
                ?? (OpenXmlElement?)worksheet.GetFirstChild<PageSetup>();
            if (anchor is not null)
            {
                worksheet.InsertBefore(autoFilter, anchor);
            }
            else
            {
                worksheet.AppendChild(autoFilter);
            }
        }
        else
        {
            autoFilter.Reference = $"A1:{ColumnFromNumber(headers.Length)}{Math.Max(1, samples.Count + 1)}";
        }

        // 表头行高略高，避免表头文字（如「本次相对时间 (ms)」）被压扁
        var sheetData = worksheet.GetFirstChild<SheetData>();
        var headerRow = sheetData?.Elements<Row>().FirstOrDefault(r => r.RowIndex?.Value == 1u);
        if (headerRow is not null)
        {
            headerRow.Height = 30d;
            headerRow.CustomHeight = true;
        }

        // 打印设置：横向、按宽度缩放到 1 页、重复表头行
        var pageSetup = worksheet.GetFirstChild<PageSetup>();
        if (pageSetup is null)
        {
            pageSetup = new PageSetup();
            worksheet.AppendChild(pageSetup);
        }

        pageSetup.Orientation = OrientationValues.Landscape;
        pageSetup.PaperSize = 9u;
        pageSetup.FitToWidth = 1u;
        pageSetup.FitToHeight = 0u;

        if (worksheet.GetFirstChild<SheetProperties>() is { } sheetPr)
        {
            var pageSetUpPr = sheetPr.GetFirstChild<PageSetupProperties>();
            if (pageSetUpPr is null)
            {
                pageSetUpPr = new PageSetupProperties();
                sheetPr.AppendChild(pageSetUpPr);
            }

            pageSetUpPr.FitToPage = true;
        }

        EnsurePrintTitleRows(workbookPart, DetailSheetName, 1);
    }

    private static string GetTestModeDisplayName(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    /// <summary>
    /// 把模板中周期 6~10 的列（V~AO）补齐为与周期 1~5 一致的格式。
    /// 模板中只有周期 1~5（B~U）的列定义了合并、对齐、数字格式与边框；周期 6~10 缺失。
    /// 做法：对每个追加周期 j（5..9），读取其对应的模板周期列（j-5，即 B~E、F~I…），
    /// 把该列在 13~41 行上的样式索引原样复制到目标列。
    /// 这样左外框、内部细框、右外框、表头与数据格式都与模板完全一致。
    /// 另外，所有周期的时间列（含周期 1~5）统一改为 0.0_ 数字格式（见 EnsureTimeColumnPrecisionStyle）。
    /// </summary>
    private static void ApplyExtraCycleRowStyles(
        WorksheetWriter writer,
        int cycleCount,
        uint timeColumnStyleIndex)
    {
        var cycleCountToStyle = cycleCount;
        for (var j = TemplateCycleCount; j < cycleCountToStyle; j++)
        {
            var sourceFirstCol = TemplateFirstColumnIndex + ((j - TemplateCycleCount) % TemplateCycleCount) * CycleColumnSpan;
            var targetFirstCol = TemplateFirstColumnIndex + j * CycleColumnSpan;
            for (var offset = 0; offset < CycleColumnSpan; offset++)
            {
                var sourceCol = ColumnFromNumber(sourceFirstCol + offset);
                var targetCol = ColumnFromNumber(targetFirstCol + offset);
                for (var row = 13; row <= TemplateCycleRowEnd; row++)
                {
                    var styleIndex = writer.GetCellStyle($"{sourceCol}{row}");
                    if (styleIndex.HasValue)
                    {
                        writer.SetCellStyle($"{targetCol}{row}", styleIndex.Value);
                    }
                }
            }
        }

        // 全部周期的时间列（第 16~41 行）统一为 0.0_，避免 176.4 显示成 176
        for (var j = 0; j < cycleCountToStyle; j++)
        {
            var timeCol = ColumnFromNumber(TemplateFirstColumnIndex + j * CycleColumnSpan + TimeColumnOffset);
            for (var row = TemplateCycleRowStart; row <= TemplateCycleRowEnd; row++)
            {
                writer.SetCellStyle($"{timeCol}{row}", timeColumnStyleIndex);
            }
        }
    }

    /// <summary>
    /// 模板中原始数据「时间」列的数字格式是 0_（整数），会把 176.4 显示为 176，与明细表 1 位小数不一致。
    /// 这里新增一个格式为 0.0_ 的单元格样式（沿用模板时间列的字体、边框与居中），返回其索引；
    /// 模板中没有样式部件时返回原样式索引。
    /// </summary>
    private static uint EnsureTimeColumnPrecisionStyle(WorkbookPart workbookPart)
    {
        var stylesPart = workbookPart.WorkbookStylesPart;
        if (stylesPart?.Stylesheet is null)
        {
            return CycleTimeStyleIndex;
        }

        var stylesheet = stylesPart.Stylesheet;
        var cellFormats = stylesheet.CellFormats;
        if (cellFormats is null)
        {
            return CycleTimeStyleIndex;
        }

        var cellFormatsList = cellFormats.Elements<CellFormat>().ToList();
        if (CycleTimeStyleIndex >= cellFormatsList.Count)
        {
            return CycleTimeStyleIndex;
        }

        var numberFormats = stylesheet.NumberingFormats;
        if (numberFormats is null)
        {
            numberFormats = new NumberingFormats();
            stylesheet.InsertAt(numberFormats, 0);
        }

        const uint preferredNumberFormatId = 200u;
        const string formatCode = "0.0_ ";
        var existingNumberFormat = numberFormats.Elements<NumberingFormat>()
            .FirstOrDefault(n => n.NumberFormatId?.Value == preferredNumberFormatId);
        uint numberFormatId;
        if (existingNumberFormat is null)
        {
            // 找一个未被占用的自定义格式 ID
            var usedIds = numberFormats.Elements<NumberingFormat>()
                .Select(n => n.NumberFormatId?.Value ?? 0u)
                .ToHashSet();
            var newId = preferredNumberFormatId;
            while (usedIds.Contains(newId))
            {
                newId++;
            }

            numberFormats.Append(new NumberingFormat { NumberFormatId = newId, FormatCode = formatCode });
            numberFormats.Count = (uint)numberFormats.Elements<NumberingFormat>().Count();
            numberFormatId = newId;
        }
        else
        {
            numberFormatId = existingNumberFormat.NumberFormatId?.Value ?? preferredNumberFormatId;
        }

        var baseFormat = cellFormatsList[(int)CycleTimeStyleIndex];
        for (var i = 0; i < cellFormatsList.Count; i++)
        {
            var xf = cellFormatsList[i];
            if (xf.NumberFormatId?.Value == numberFormatId &&
                xf.FontId?.Value == baseFormat.FontId?.Value &&
                xf.BorderId?.Value == baseFormat.BorderId?.Value &&
                xf.FillId?.Value == baseFormat.FillId?.Value)
            {
                return (uint)i;
            }
        }

        var newFormat = (CellFormat)baseFormat.Clone();
        newFormat.NumberFormatId = numberFormatId;
        newFormat.ApplyNumberFormat = true;
        cellFormats.Append(newFormat);
        cellFormats.Count = (uint)cellFormats.Elements<CellFormat>().Count();
        return (uint)cellFormatsList.Count;
    }

    private static uint ResolveDetailStyleIndex(WorkbookPart workbookPart, bool isHeader, string? numberFormatCode = null)
    {
        var stylesPart = workbookPart.WorkbookStylesPart;
        if (stylesPart?.Stylesheet is null)
        {
            return 0;
        }

        var stylesheet = stylesPart.Stylesheet;
        var fonts = stylesheet.Fonts ??= new Fonts();
        var fills = stylesheet.Fills ??= new Fills();
        var borders = stylesheet.Borders ??= new Borders();
        var cellFormats = stylesheet.CellFormats ??= new CellFormats();
        var numFmtId = numberFormatCode is null ? 0u : GetOrCreateNumberFormat(stylesheet, numberFormatCode);
        return EnsureDetailStyle(
            fonts,
            fills,
            borders,
            cellFormats,
            isHeader,
            numFmtId);
    }

    /// <summary>获取或创建自定义数字格式，返回 numFmtId（从 200 起避开内置格式）。</summary>
    private static uint GetOrCreateNumberFormat(Stylesheet stylesheet, string formatCode)
    {
        var numberingFormats = stylesheet.NumberingFormats;
        if (numberingFormats is null)
        {
            numberingFormats = new NumberingFormats();
            stylesheet.InsertAt(numberingFormats, 0);
        }

        var existing = numberingFormats.Elements<NumberingFormat>()
            .FirstOrDefault(n => string.Equals(n.FormatCode?.Value, formatCode, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing.NumberFormatId?.Value ?? 200u;
        }

        var usedIds = numberingFormats.Elements<NumberingFormat>()
            .Select(n => n.NumberFormatId?.Value ?? 0u)
            .ToHashSet();
        var newId = 200u;
        while (usedIds.Contains(newId))
        {
            newId++;
        }

        numberingFormats.AppendChild(new NumberingFormat
        {
            NumberFormatId = newId,
            FormatCode = formatCode
        });
        numberingFormats.Count = (uint)numberingFormats.Elements<NumberingFormat>().Count();
        return newId;
    }

    private static uint EnsureDetailStyle(
        Fonts fonts,
        Fills fills,
        Borders borders,
        CellFormats cellFormats,
        bool isHeader,
        uint numFmtId = 0u)
    {
        // 细灰色边框（ARGB hex FF999999），表头浅灰底（FFF2F2F2）
        // 注意：OOXML 的 ST_HexColor 要求带 Alpha 的 8 位 ARGB，6 位写法（如 "999999"）不符合 schema
        const string borderColor = "FF999999";
        const string headerFillColor = "FFF2F2F2";
        const string fontName = "宋体";
        const double fontSize = 10d;

        var fontId = GetOrCreateFont(fonts, fontName, fontSize, isHeader);
        var fillId = isHeader ? GetOrCreateFill(fills, headerFillColor) : 0u;
        var borderId = GetOrCreateBorder(borders, borderColor);

        var cellFormatsList = cellFormats.Elements<CellFormat>().ToList();
        for (var i = 0; i < cellFormatsList.Count; i++)
        {
            var xf = cellFormatsList[i];
            if (xf.FontId?.Value == fontId &&
                xf.FillId?.Value == fillId &&
                xf.BorderId?.Value == borderId &&
                xf.NumberFormatId?.Value == numFmtId &&
                xf.Alignment?.Horizontal?.Value == HorizontalAlignmentValues.Center &&
                xf.Alignment?.Vertical?.Value == VerticalAlignmentValues.Center)
            {
                return (uint)i;
            }
        }

        cellFormats.Append(new CellFormat
        {
            FontId = fontId,
            FillId = fillId,
            BorderId = borderId,
            NumberFormatId = numFmtId,
            FormatId = 0,
            ApplyNumberFormat = numFmtId != 0u,
            ApplyFont = true,
            ApplyFill = true,
            ApplyBorder = true,
            ApplyAlignment = true,
            Alignment = new Alignment
            {
                Horizontal = HorizontalAlignmentValues.Center,
                Vertical = VerticalAlignmentValues.Center
            }
        });
        cellFormats.Count = (uint)cellFormats.Elements<CellFormat>().Count();
        return (uint)cellFormatsList.Count;
    }

    private static uint GetOrCreateFont(Fonts fonts, string fontName, double size, bool bold)
    {
        var fontsList = fonts.Elements<Font>().ToList();
        for (var i = 0; i < fontsList.Count; i++)
        {
            var f = fontsList[i];
            if (f.FontSize?.Val?.Value == size &&
                (f.Bold is not null) == bold &&
                f.FontName?.Val?.Value == fontName)
            {
                return (uint)i;
            }
        }

        var font = new Font();
        if (bold)
        {
            font.Bold = new Bold();
        }

        font.FontSize = new FontSize { Val = size };
        font.FontName = new FontName { Val = fontName };
        fonts.Append(font);
        fonts.Count = (uint)fonts.Elements<Font>().Count();
        return (uint)fontsList.Count;
    }

    private static uint GetOrCreateFill(Fills fills, string colorHex)
    {
        var fillsList = fills.Elements<Fill>().ToList();
        for (var i = 0; i < fillsList.Count; i++)
        {
            var fill = fillsList[i];
            if (fill.PatternFill?.PatternType?.Value == PatternValues.Solid &&
                string.Equals(fill.PatternFill.ForegroundColor?.Rgb?.Value, colorHex, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)i;
            }
        }

        fills.Append(new Fill
        {
            PatternFill = new PatternFill
            {
                PatternType = PatternValues.Solid,
                ForegroundColor = new ForegroundColor { Rgb = colorHex }
            }
        });
        fills.Count = (uint)fills.Elements<Fill>().Count();
        return (uint)fillsList.Count;
    }

    private static uint GetOrCreateBorder(Borders borders, string colorHex)
    {
        var bordersList = borders.Elements<Border>().ToList();
        for (var i = 0; i < bordersList.Count; i++)
        {
            var b = bordersList[i];
            if (b.LeftBorder?.Style?.Value == BorderStyleValues.Thin &&
                b.LeftBorder?.Color?.Rgb == colorHex &&
                b.RightBorder?.Style?.Value == BorderStyleValues.Thin &&
                b.RightBorder?.Color?.Rgb == colorHex &&
                b.TopBorder?.Style?.Value == BorderStyleValues.Thin &&
                b.TopBorder?.Color?.Rgb == colorHex &&
                b.BottomBorder?.Style?.Value == BorderStyleValues.Thin &&
                b.BottomBorder?.Color?.Rgb == colorHex)
            {
                return (uint)i;
            }
        }

        borders.Append(new Border
        {
            LeftBorder = new LeftBorder { Style = BorderStyleValues.Thin, Color = new Color { Rgb = colorHex } },
            RightBorder = new RightBorder { Style = BorderStyleValues.Thin, Color = new Color { Rgb = colorHex } },
            TopBorder = new TopBorder { Style = BorderStyleValues.Thin, Color = new Color { Rgb = colorHex } },
            BottomBorder = new BottomBorder { Style = BorderStyleValues.Thin, Color = new Color { Rgb = colorHex } }
        });
        borders.Count = (uint)borders.Elements<Border>().Count();
        return (uint)bordersList.Count;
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

        public void EnsureColumns(int minColumn, int maxColumn)
        {
            var columns = _worksheet.GetFirstChild<Columns>();
            if (columns is null)
            {
                columns = new Columns();
                _worksheet.InsertBefore(columns, _sheetData);
            }

            // 明细表各列宽度：按表头文字实际显示宽度设置（中文按 2 个字符计），避免表头被截断
            double[] widths = { 6, 10, 24, 19, 14, 14, 18, 18, 10, 18, 14, 14, 14, 14, 20, 16, 22 };
            for (var col = minColumn; col <= maxColumn; col++)
            {
                var width = col - 1 < widths.Length ? widths[col - 1] : 14;
                columns.Append(new Column
                {
                    Min = (uint)col,
                    Max = (uint)col,
                    Width = width,
                    CustomWidth = true
                });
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

        public void SetCell(string cellReference, string? value, uint? styleIndex = null)
        {
            var cell = GetOrCreateCell(cellReference);
            if (styleIndex.HasValue)
            {
                cell.StyleIndex = styleIndex.Value;
            }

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

        /// <summary>
        /// 写入真正的日期时间单元格：数值为 OLE 自动化日期序列号（与 Excel 自身保存日期的方式一致），
        /// 显示格式由单元格数字格式（如 yyyy-mm-dd hh:mm:ss.000）决定，可排序、筛选、计算。
        /// </summary>
        public void SetDateTimeCell(string cellReference, DateTime value, uint? styleIndex = null)
        {
            var cell = GetOrCreateCell(cellReference);
            if (styleIndex.HasValue)
            {
                cell.StyleIndex = styleIndex.Value;
            }

            cell.DataType = null;
            cell.CellValue = new CellValue(value.ToOADate().ToString("R", CultureInfo.InvariantCulture));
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
