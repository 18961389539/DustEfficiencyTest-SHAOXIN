using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DustEfficiencyTest.Core.Models;
using C = DocumentFormat.OpenXml.Drawing.Charts;

namespace DustEfficiencyTest.Core.Services;

public sealed partial class DataExportService
{
    private const int LegacyCycleRowCount = 26;
    private const int LegacyBlockRowCount = 13;
    private const int LegacyPrintAreaLastRow = 73;
    private const int LegacyExtraCycleStartColumn = 22; // V 列（周期 6 起点）

    internal sealed record CycleGrid(
        double[] Times,
        double[] Positions,
        double[] Powers,
        double[] Forces,
        string[] TimeTexts,
        string[] PositionTexts,
        string[] PowerTexts,
        string[] ForceTexts,
        bool[] HasValue,
        bool FirstBlockIsPush = false)
    {
        public bool AnyData => HasValue.Any(v => v);

        /// <summary>某一段（拉力/推力）是否存在有效点。</summary>
        public bool HasAnyValue(int start, int count)
        {
            for (var i = start; i < start + count && i < HasValue.Length; i++)
            {
                if (HasValue[i])
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>只对真实采样点求平均；该段没有任何有效点时返回 null（缺行不再补 0 参与平均）。</summary>
        public double? AverageForce(int start, int count)
        {
            var sum = 0d;
            var n = 0;
            for (var i = start; i < start + count && i < Forces.Length; i++)
            {
                if (i < HasValue.Length && HasValue[i])
                {
                    sum += Forces[i];
                    n++;
                }
            }

            return n > 0 ? sum / n : null;
        }
    }

    /// <summary>
    /// 把单个周期的有效采样点整理成报表两段（各 13 行）：
    /// 同时存在拉力与推力点时按方向分段，并把「从吸灰起点出发」的单程排在第一段，
    /// 使报表前 13 行的 100 ms 对应起点附近位置（200 → 900 mm 时 100 ms ≈ 250 mm）；
    /// 否则按顺序分为两段，保持旧数据兼容。
    /// 每段取连续的 13 个表格采样点；采集端已把 20 ms 原始流线性插值到精确的 100 ms 网格
    /// （100 → 1300 ms），因此位置差与 100 ms 时间步长严格对应。
    /// </summary>
    private static (List<MeasurementSample> FirstBlock, List<MeasurementSample> SecondBlock, bool FirstBlockIsPush) FitCycleBlocks(
        IReadOnlyList<MeasurementSample> points)
    {
        var pullPoints = points.Where(p => p.ForceDirection == ForceDirection.Pull).ToList();
        var pushPoints = points.Where(p => p.ForceDirection == ForceDirection.Push).ToList();
        if (pullPoints.Count > 0 && pushPoints.Count > 0)
        {
            // 两组首个点分别是各单程刚进入有效区间的位置：更接近吸灰起点的那段先走。
            // 200→900 为 Push、900→200 为 Pull 时，Push 首点约 250 mm、Pull 首点约 850 mm，故 Push 在前。
            var startPos = points[0].StartPosition;
            var endPos = points[0].EndPosition;
            var low = Math.Min(startPos, endPos);
            var high = Math.Max(startPos, endPos);
            var origin = startPos <= endPos ? low : high; // 两端未配置时默认起点为较低位置端
            var firstIsPush = Math.Abs(pushPoints[0].Distance - origin)
                < Math.Abs(pullPoints[0].Distance - origin);
            return firstIsPush
                ? (pushPoints.Take(LegacyBlockRowCount).ToList(),
                   pullPoints.Take(LegacyBlockRowCount).ToList(),
                   FirstBlockIsPush: true)
                : (pullPoints.Take(LegacyBlockRowCount).ToList(),
                   pushPoints.Take(LegacyBlockRowCount).ToList(),
                   FirstBlockIsPush: false);
        }

        return (
            points.Take(LegacyBlockRowCount).ToList(),
            points.Skip(LegacyBlockRowCount).Take(LegacyBlockRowCount).ToList(),
            FirstBlockIsPush: false);
    }

    /// <summary>
    /// 取 PLC 读回的起始位置作为导出位置偏移基准（采样点随拍携带的 StartPosition/EndPosition，
    /// 对应 D3016/D3018）。标准配置 200~900 时基准为 200，导出位置 250 显示为 50；
    /// 起止位置反向配置时取较低端，避免出现负位置；两端都未配置时返回 0，位置保持绝对值。
    /// </summary>
    internal static double ResolvePositionOffset(IReadOnlyList<MeasurementSample> points)
    {
        foreach (var point in points)
        {
            var start = double.IsFinite(point.StartPosition) && point.StartPosition > 0d
                ? point.StartPosition
                : 0d;
            var end = double.IsFinite(point.EndPosition) && point.EndPosition > 0d
                ? point.EndPosition
                : 0d;
            if (start > 0d && end > 0d)
            {
                return Math.Min(start, end);
            }

            if (start > 0d)
            {
                return start;
            }

            if (end > 0d)
            {
                return end;
            }
        }

        return 0d;
    }

    /// <summary>按报表第一段实际方向返回两段的均值标签（第一段、第二段）。</summary>
    internal static (string First, string Second) GetForceAverageLabels(bool firstBlockIsPush, bool isEnglish) =>
        firstBlockIsPush
            ? (isEnglish ? "Average push force" : "推力均值", isEnglish ? "Average pull force" : "拉力均值")
            : (isEnglish ? "Average pull force" : "拉力均值", isEnglish ? "Average push force" : "推力均值");

    private static void WriteLegacyFormatSheets(
        WorkbookPart workbookPart,
        Sheets sheetsElement,
        List<Sheet> sheets,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> validSamples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        ReportHeaderInfo reportHeader,
        CancellationToken cancellationToken)
    {
        var maxCycles = Math.Max(TemplateCycleCount, cycleGroups.Count);
        var grids = BuildCycleGrids(cycleGroups, session.PositionDecimalPlaces, maxCycles);

        // 模板前两张表分别为中文、英文记录表（表名 38048.2测试记录 / 38048.2 Test Record）。
        var contentSheets = sheets.Take(2).ToList();
        for (var sheetIndex = 0; sheetIndex < contentSheets.Count; sheetIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = contentSheets[sheetIndex];
            var isEnglish = sheetIndex == 1;
            var worksheetPart = (WorksheetPart)workbookPart.GetPartById(sheet.Id!);
            var writer = new WorksheetWriter(worksheetPart);

            var worksheet = worksheetPart.Worksheet;
            NormalizeTemplateLabels(workbookPart, worksheet);
            if (maxCycles > TemplateCycleCount)
            {
                PrepareLegacyExtraCycleColumns(writer, maxCycles, isEnglish);
            }

            FillLegacyHeader(writer, session, validSamples, cycleGroups, isEnglish, reportHeader);
            FillLegacyCycles(writer, grids, cycleGroups, maxCycles);
            FillLegacyResult(writer, session, validSamples, cycleGroups, grids, maxCycles, isEnglish);
            UpdateLegacyFormulaCaches(writer, grids, maxCycles);
            worksheetPart.Worksheet.Save();
        }

        UpdateLegacyCharts(workbookPart, contentSheets, grids, cycleGroups.Count);
        UpdateLegacyPrintArea(workbookPart, maxCycles);
        EnableFullRecalculation(workbookPart);

        // 移除模板中残留的空工作表（Sheet1 / Sheet2）。
        RemoveUnusedSheets(workbookPart, sheetsElement, sheets[0], sheets);
    }

    internal static List<CycleGrid> BuildCycleGrids(
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        int positionDecimalPlaces,
        int maxCycles)
    {
        var grids = new List<CycleGrid>(maxCycles);
        for (var j = 0; j < maxCycles; j++)
        {
            // 有施力方向数据时：前 13 行取从吸灰起点出发的单程、后 13 行取回程；
            // 没有方向信息（旧数据/测试）时按顺序取 26 个连续采样点。
            var points = j < cycleGroups.Count
                ? cycleGroups[j].AllPoints
                : new List<MeasurementSample>();
            var (firstBlock, secondBlock, firstBlockIsPush) = FitCycleBlocks(points);
            // 导出位置按 PLC 读回的吸灰起始位置归零：显示值 = 原始距离 − StartPosition（如 250 → 50）。
            var positionOffset = ResolvePositionOffset(points);
            var times = new double[LegacyCycleRowCount];
            var positions = new double[LegacyCycleRowCount];
            var powers = new double[LegacyCycleRowCount];
            var forces = new double[LegacyCycleRowCount];
            var timeTexts = new string[LegacyCycleRowCount];
            var positionTexts = new string[LegacyCycleRowCount];
            var powerTexts = new string[LegacyCycleRowCount];
            var forceTexts = new string[LegacyCycleRowCount];
            var hasValue = new bool[LegacyCycleRowCount];

            for (var k = 0; k < LegacyCycleRowCount; k++)
            {
                // 旧版报表的原始数据区每周期固定 26 行（前后两段各 13 行）：
                // 时间列固定按采样节拍 100 → 1300 ms 循环（与空行时间序列一致），共两轮。
                var blockIndex = k % LegacyBlockRowCount;
                var gridTime = (blockIndex + 1) * 100d;
                timeTexts[k] = gridTime.ToString("F1", CultureInfo.InvariantCulture);
                times[k] = gridTime;

                var block = k < LegacyBlockRowCount ? firstBlock : secondBlock;
                if (blockIndex < block.Count)
                {
                    var pt = block[blockIndex];
                    var relativeDistance = Math.Max(0d, pt.Distance - positionOffset);
                    positionTexts[k] = PositionValueFormat.Format(relativeDistance, positionDecimalPlaces);
                    powerTexts[k] = pt.Power.ToString("F2", CultureInfo.InvariantCulture);
                    forceTexts[k] = pt.Pressure.ToString("F2", CultureInfo.InvariantCulture);
                    hasValue[k] = true;
                }
                else
                {
                    // 缺失行保持空白单元格（不写 0），避免假的 0 参与均值或出现在图表里。
                    positionTexts[k] = string.Empty;
                    powerTexts[k] = string.Empty;
                    forceTexts[k] = string.Empty;
                    hasValue[k] = false;
                }

                positions[k] = ParseNumber(positionTexts[k], 0d);
                powers[k] = ParseNumber(powerTexts[k], 0d);
                forces[k] = ParseNumber(forceTexts[k], 0d);
            }

            grids.Add(new CycleGrid(
                times,
                positions,
                powers,
                forces,
                timeTexts,
                positionTexts,
                powerTexts,
                forceTexts,
                hasValue,
                firstBlockIsPush));
        }

        return grids;
    }

    private static double ParseNumber(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static void PrepareLegacyExtraCycleColumns(WorksheetWriter writer, int maxCycles, bool isEnglish)
    {
        var worksheet = writer.Worksheet;
        var lastColumn = TemplateFirstCycleColumnIndex + maxCycles * CycleColumnSpan - 1;

        // 1) 列宽：周期 6 起与周期 1 相同的列宽，其余尾部列保持原样。
        var columns = worksheet.GetFirstChild<Columns>();
        if (columns is not null)
        {
            foreach (var col in columns.Elements<Column>()
                         .Where(c => (c.Min?.Value ?? 0u) >= LegacyExtraCycleStartColumn)
                         .ToList())
            {
                columns.RemoveChild(col);
            }

            columns.AppendChild(new Column
            {
                Min = LegacyExtraCycleStartColumn,
                Max = (uint)lastColumn,
                Width = 10.74,
                Style = 2,
                CustomWidth = true
            });
            if (lastColumn < 257)
            {
                columns.AppendChild(new Column
                {
                    Min = (uint)(lastColumn + 1),
                    Max = 257,
                    Width = 7.99,
                    Style = 1,
                    CustomWidth = false
                });
            }
        }

        var mergeCells = worksheet.GetFirstChild<MergeCells>();
        for (var j = TemplateCycleCount; j < maxCycles; j++)
        {
            var targetStart = TemplateFirstCycleColumnIndex + j * CycleColumnSpan;
            for (var offset = 0; offset < CycleColumnSpan; offset++)
            {
                var sourceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + offset);
                var targetCol = ColumnFromNumber(targetStart + offset);
                for (var row = 13; row <= TemplateCycleRowEnd; row++)
                {
                    var style = writer.GetCellStyle($"{sourceCol}{row}");
                    if (style.HasValue)
                    {
                        writer.SetCellStyle($"{targetCol}{row}", style.Value);
                    }
                }
            }

            // 第 42/43 行：功率列放均值标签、移动阻力列放 AVERAGE 公式。
            var powerCol = ColumnFromNumber(targetStart + PowerColumnOffset);
            var forceCol = ColumnFromNumber(targetStart + PressureColumnOffset);
            foreach (var (row, labelSource, formulaSource) in new[]
                     {
                         (42, "D42", "E42"),
                         (43, "D43", "E43")
                     })
            {
                var labelStyle = writer.GetCellStyle(labelSource);
                if (labelStyle.HasValue)
                {
                    writer.SetCellStyle($"{powerCol}{row}", labelStyle.Value);
                }

                var formulaStyle = writer.GetCellStyle(formulaSource);
                if (formulaStyle.HasValue)
                {
                    writer.SetCellStyle($"{forceCol}{row}", formulaStyle.Value);
                }
            }

            if (mergeCells is not null)
            {
                var mergeRef = $"{ColumnFromNumber(targetStart)}13:{ColumnFromNumber(targetStart + CycleColumnSpan - 1)}13";
                if (!mergeCells.Elements<MergeCell>()
                        .Any(m => string.Equals(m.Reference?.Value, mergeRef, StringComparison.OrdinalIgnoreCase)))
                {
                    mergeCells.AppendChild(new MergeCell { Reference = mergeRef });
                }
            }

            writer.SetCell($"{ColumnFromNumber(targetStart)}13", $"周期：{j + 1}");
            writer.SetCell($"{ColumnFromNumber(targetStart)}14", isEnglish ? "Time" : "时间");
            writer.SetCell($"{ColumnFromNumber(targetStart + 1)}14", isEnglish ? "Location" : "位置");
            writer.SetCell($"{ColumnFromNumber(targetStart + 2)}14", isEnglish ? "Power" : "功率");
            writer.SetCell($"{ColumnFromNumber(targetStart + 3)}14", isEnglish ? "Force" : "移动阻力");
            writer.SetCell($"{ColumnFromNumber(targetStart)}15", "ms");
            writer.SetCell($"{ColumnFromNumber(targetStart + 1)}15", "mm");
            writer.SetCell($"{ColumnFromNumber(targetStart + 2)}15", "W");
            writer.SetCell($"{ColumnFromNumber(targetStart + 3)}15", "N");
        }

        if (mergeCells is not null)
        {
            mergeCells.Count = (uint)mergeCells.Elements<MergeCell>().Count();
        }
    }

    private static void FillLegacyHeader(
        WorksheetWriter writer,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        bool isEnglish,
        ReportHeaderInfo reportHeader)
    {
        var header = ResolveHeaderSummary(session, samples, cycleGroups);
        // B2 由公司名（可配置）+ 模板固定标题组成，保留模板原有合并单元格与样式。
        var companyName = isEnglish
            ? reportHeader.EffectiveCompanyNameEnglish
            : reportHeader.EffectiveCompanyNameChinese;
        var titleSuffix = isEnglish
            ? "\nVacuum cleaner dust collection performance test record"
            : "\n吸尘器吸尘能力测试记录";

        // 标题、编号、部门、测试员等文本字段显式按字符串写入，避免 "00123" 之类的编号被当成数字丢弃前导零。
        var textValues = new Dictionary<string, string>
        {
            ["B2"] = companyName + titleSuffix,
            ["R2"] = isEnglish
                ? reportHeader.EffectiveTestNumberEnglish(session.SessionName)
                : reportHeader.EffectiveTestNumberChinese(session.SessionName),
            ["R3"] = reportHeader.EffectiveProductNumber,
            ["R4"] = isEnglish ? reportHeader.EffectiveDepartmentEnglish : reportHeader.EffectiveDepartmentChinese,
            ["R5"] = StandardMultiTrialEvaluator.StandardName,
            ["R6"] = reportHeader.EffectiveOperator,
            ["D8"] = isEnglish ? "Dust collection performance test" : "吸灰器吸灰能力测试"
        };

        var values = new Dictionary<string, string>
        {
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

        if (reportHeader.HasProductName)
        {
            ApplyProductNameRow(writer, isEnglish, reportHeader.EffectiveProductName);
        }

        foreach (var pair in textValues)
        {
            writer.SetTextCell(pair.Key, pair.Value);
        }

        foreach (var pair in values)
        {
            writer.SetCell(pair.Key, pair.Value);
        }
    }

    /// <summary>
    /// 在不移动任何后续行号的前提下，把第 7 行右侧拆出「产品名称」标签与值：
    /// B7:N7 保留「程序信息：」，O7:Q7 / R7:U7 复用第 6 行的标签与值样式。
    /// 仅当用户填写了产品名称时启用，留空时报表版式与旧版完全一致。
    /// </summary>
    private static void ApplyProductNameRow(WorksheetWriter writer, bool isEnglish, string productName)
    {
        var mergeCells = writer.Worksheet.GetFirstChild<MergeCells>();
        if (mergeCells is not null)
        {
            var row7Merge = mergeCells.Elements<MergeCell>()
                .FirstOrDefault(m => string.Equals(m.Reference?.Value, "B7:U7", StringComparison.OrdinalIgnoreCase));
            if (row7Merge is not null)
            {
                row7Merge.Reference = "B7:N7";
                mergeCells.Append(new MergeCell { Reference = "O7:Q7" }, new MergeCell { Reference = "R7:U7" });
                mergeCells.Count = (uint)mergeCells.Elements<MergeCell>().Count();
            }
        }

        var labelStyle = writer.GetCellStyle("O6");
        var valueStyle = writer.GetCellStyle("R6");
        if (labelStyle.HasValue)
        {
            writer.SetCellStyle("O7", labelStyle.Value);
        }

        if (valueStyle.HasValue)
        {
            writer.SetCellStyle("R7", valueStyle.Value);
        }

        writer.SetTextCell("O7", isEnglish ? "Product name" : "产品名称");
        writer.SetTextCell("R7", productName);
    }

    private static void FillLegacyCycles(
        WorksheetWriter writer,
        IReadOnlyList<CycleGrid> grids,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        int maxCycles)
    {
        for (var j = 0; j < maxCycles; j++)
        {
            var grid = grids[j];
            var timeCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + TimeColumnOffset);
            var posCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PositionColumnOffset);
            var powerCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PowerColumnOffset);
            var forceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PressureColumnOffset);

            if (j < cycleGroups.Count)
            {
                writer.SetCell($"{timeCol}13", $"周期：{cycleGroups[j].CycleNumber}");
            }

            for (var k = 0; k < LegacyCycleRowCount; k++)
            {
                var row = TemplateCycleRowStart + k;
                writer.SetCell($"{timeCol}{row}", grid.TimeTexts[k]);
                writer.SetCell($"{posCol}{row}", grid.PositionTexts[k]);
                writer.SetCell($"{powerCol}{row}", grid.PowerTexts[k]);
                writer.SetCell($"{forceCol}{row}", grid.ForceTexts[k]);
            }
        }
    }

    private static void FillLegacyResult(
        WorksheetWriter writer,
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> samples,
        IReadOnlyList<(int CycleNumber, List<MeasurementSample> AllPoints, List<MeasurementSample> CurvePoints)> cycleGroups,
        IReadOnlyList<CycleGrid> grids,
        int maxCycles,
        bool isEnglish)
    {
        var energy = ComputeEnergySummary(session, cycleGroups);
        var durationCells = new[] { "D45", "H45", "L45", "P45", "T45" };
        var avgPowerCells = new[] { "D46", "H46", "L46", "P46", "T46" };
        for (var i = 0; i < TemplateCycleCount; i++)
        {
            if (i < cycleGroups.Count && cycleGroups[i].AllPoints.Count > 0)
            {
                writer.SetCell(durationCells[i], energy.Cycles[i].DurationSeconds.ToString("F2", CultureInfo.InvariantCulture));
                writer.SetCell(avgPowerCells[i], energy.Cycles[i].AveragePower.ToString("F2", CultureInfo.InvariantCulture));
            }
            else
            {
                // 没有数据的周期留空，不写假的 0.00。
                writer.SetCell(durationCells[i], null);
                writer.SetCell(avgPowerCells[i], null);
            }
        }

        writer.SetCell("D47", energy.TotalDurationSeconds.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("H47", energy.OverallAveragePower.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("L47", energy.UnitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture));

        // 模板前 5 个周期的标签固定为「拉力均值/推力均值」；当第一段实际为推力段时交换标签，保证与数据一致。
        for (var j = 0; j < Math.Min(TemplateCycleCount, maxCycles); j++)
        {
            if (!grids[j].FirstBlockIsPush || !grids[j].AnyData)
            {
                continue;
            }

            var powerCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PowerColumnOffset);
            var (firstLabel, secondLabel) = GetForceAverageLabels(firstBlockIsPush: true, isEnglish);
            writer.SetCell($"{powerCol}42", firstLabel);
            writer.SetCell($"{powerCol}43", secondLabel);
        }

        // 总拉力/总推力均值标签与第一段实际方向保持一致。
        if (grids.Any(g => g.FirstBlockIsPush && g.AnyData))
        {
            writer.SetCell("M47", isEnglish ? "Average push force" : "总推力均值");
            writer.SetCell("Q47", isEnglish ? "Average pull force" : "总拉力均值");
        }

        // 周期 6 及以后：在第 42/43 行补齐拉力/推力均值标签与公式。
        for (var j = TemplateCycleCount; j < maxCycles; j++)
        {
            var powerCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PowerColumnOffset);
            var forceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PressureColumnOffset);
            var firstAverage = grids[j].AverageForce(0, LegacyBlockRowCount);
            var secondAverage = grids[j].AverageForce(LegacyBlockRowCount, LegacyBlockRowCount);
            var (firstLabel, secondLabel) = GetForceAverageLabels(grids[j].FirstBlockIsPush, isEnglish);
            writer.SetCell($"{powerCol}42", firstLabel);
            writer.SetFormulaCell(
                $"{forceCol}42",
                $"IFERROR(AVERAGE({forceCol}16:{forceCol}28),\"\")",
                firstAverage);
            writer.SetCell($"{powerCol}43", secondLabel);
            writer.SetFormulaCell(
                $"{forceCol}43",
                $"IFERROR(AVERAGE({forceCol}29:{forceCol}41),\"\")",
                secondAverage);
        }

        var weighing = ResolveWeighing(session);
        var labels = GetLegacyWeighingLabels(session.TestMode, isEnglish);

        writer.SetCell("B48", labels.SectionTitle);
        writer.SetCell("B49", labels.BrushWidth);
        writer.SetCell("D49", session.BrushWidthMillimeters.ToString("F2", CultureInfo.InvariantCulture));
        writer.SetCell("F49", labels.DustWeight);
        writer.SetCell("H49", weighing.DustWeightText);
        writer.SetCell("J49", labels.BinEmpty);
        writer.SetCell("L49", weighing.BinEmptyText);
        writer.SetCell("N49", labels.BinAfter);
        writer.SetCell("P49", weighing.BinAfterText);
        writer.SetCell("R49", labels.Ability);
        writer.SetCell("T49", weighing.AbilityText);
    }

    internal sealed record LegacyWeighingLabels(
        string SectionTitle,
        string BrushWidth,
        string DustWeight,
        string BinEmpty,
        string BinAfter,
        string Ability);

    internal static LegacyWeighingLabels GetLegacyWeighingLabels(TestMode mode, bool isEnglish)
    {
        if (isEnglish)
        {
            return mode switch
            {
                TestMode.FloorCrevice => new LegacyWeighingLabels(
                    "Floor crevice dust removal ability：",
                    "Brush Width（mm）",
                    "Slat net weight（g）",
                    "Slat with dust weight（g）",
                    "Slat weight after cleaning（g）",
                    "Dust removal rate（%）"),
                TestMode.HardFloor => new LegacyWeighingLabels(
                    "Hard floor dust removal ability：",
                    "Brush Width（mm）",
                    "Apply dust weight（g）",
                    "Dry cloth net weight（g）",
                    "Cloth weight after wiping（g）",
                    "Dust removal rate（%）"),
                _ => new LegacyWeighingLabels(
                    "Vacuuming ability of carpet：",
                    "Brush Width（mm）",
                    "Apply dust weight（g）",
                    "Dust weight-Original（g）",
                    "Dust weight-After（g）",
                    "Vacuuming rate（%）")
            };
        }

        return mode switch
        {
            TestMode.FloorCrevice => new LegacyWeighingLabels(
                "地板缝吸灰能力：",
                "地刷宽度（mm）",
                "板条净重（g）",
                "板条和灰总重（g）",
                "吸灰后板条重量（g）",
                "除尘能力（%）"),
            TestMode.HardFloor => new LegacyWeighingLabels(
                "硬地板吸灰能力：",
                "地刷宽度（mm）",
                "施加灰尘重量（g）",
                "干布净重（g）",
                "擦拭后干布重（g）",
                "吸灰率（%）"),
            _ => new LegacyWeighingLabels(
                "地毯吸尘能力：",
                "地刷宽度（mm）",
                "施加灰尘重量（g）",
                "储尘器初始重量（g）",
                "吸尘后储尘器重量（g）",
                "吸尘率（%）")
        };
    }

    private static void UpdateLegacyFormulaCaches(
        WorksheetWriter writer,
        IReadOnlyList<CycleGrid> grids,
        int maxCycles)
    {
        var pullAverages = new double?[maxCycles];
        var pushAverages = new double?[maxCycles];
        var pullCells = new List<string>(maxCycles);
        var pushCells = new List<string>(maxCycles);
        for (var j = 0; j < maxCycles; j++)
        {
            var grid = grids[j];
            pullAverages[j] = grid.AverageForce(0, LegacyBlockRowCount);
            pushAverages[j] = grid.AverageForce(LegacyBlockRowCount, LegacyBlockRowCount);
            var forceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + j * CycleColumnSpan + PressureColumnOffset);
            // 空行留空 + AVERAGE 自动忽略空白，公式用 IFERROR 保证没有有效点的段显示空而不是 #DIV/0!。
            writer.SetFormulaCell(
                $"{forceCol}42",
                $"IFERROR(AVERAGE({forceCol}16:{forceCol}28),\"\")",
                pullAverages[j]);
            writer.SetFormulaCell(
                $"{forceCol}43",
                $"IFERROR(AVERAGE({forceCol}29:{forceCol}41),\"\")",
                pushAverages[j]);
            pullCells.Add($"{forceCol}42");
            pushCells.Add($"{forceCol}43");
        }

        // 总拉力/总推力均值只对实际有数据的周期求平均（缺数据周期的均值单元格为空文本，会被 AVERAGE 忽略）。
        var validPull = pullAverages.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        var validPush = pushAverages.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        double? totalPull = validPull.Count > 0 ? validPull.Average() : null;
        double? totalPush = validPush.Count > 0 ? validPush.Average() : null;

        // 无论是否超过 5 个周期，都写入正确的总均值公式（模板原来的 T47 错误引用了 L43/P43/T43）。
        writer.SetFormulaCell("P47", $"IFERROR(AVERAGE({string.Join(',', pullCells)}),\"\")", totalPull);
        writer.SetFormulaCell("T47", $"IFERROR(AVERAGE({string.Join(',', pushCells)}),\"\")", totalPush);
    }

    private static void UpdateLegacyCharts(
        WorkbookPart workbookPart,
        IReadOnlyList<Sheet> contentSheets,
        IReadOnlyList<CycleGrid> grids,
        int actualCycleCount)
    {
        // 只保留实际有数据的周期系列（至少 1 条，避免空图表），不再固定画 5 条系列。
        var seriesCount = Math.Max(1, actualCycleCount);
        for (var index = 0; index < contentSheets.Count; index++)
        {
            var sheet = contentSheets[index];
            var sheetName = sheet.Name?.Value;
            if (string.IsNullOrWhiteSpace(sheetName))
            {
                continue;
            }

            var isEnglish = index == 1;
            var worksheetPart = (WorksheetPart)workbookPart.GetPartById(sheet.Id!);
            // 与 PDF 图表口径一致：横轴位置（mm）、纵轴移动阻力（N），英文页统一用半角括号。
            NormalizeChartAxisTitles(worksheetPart, isEnglish);

            var chartPart = worksheetPart.DrawingsPart?.ChartParts.FirstOrDefault();
            if (chartPart?.ChartSpace is null)
            {
                continue;
            }

            var scatterChart = chartPart.ChartSpace
                .Descendants<C.ScatterChart>()
                .FirstOrDefault();
            if (scatterChart is null)
            {
                continue;
            }

            var seriesElements = scatterChart
                .Elements<C.ScatterChartSeries>()
                .ToList();
            if (seriesElements.Count == 0)
            {
                continue;
            }

            var templateSeries = seriesElements.ToList();
            var seriesAnchor = scatterChart
                .Elements()
                .FirstOrDefault(e => e is C.DataLabels or C.AxisId);

            for (var i = 0; i < seriesCount; i++)
            {
                C.ScatterChartSeries series;
                if (i < seriesElements.Count)
                {
                    series = seriesElements[i];
                }
                else
                {
                    series = (C.ScatterChartSeries)templateSeries[i % templateSeries.Count].CloneNode(true);
                    if (seriesAnchor is not null)
                    {
                        scatterChart.InsertBefore(series, seriesAnchor);
                    }
                    else
                    {
                        scatterChart.AppendChild(series);
                    }

                    var idx = series.GetFirstChild<C.Index>();
                    if (idx is not null)
                    {
                        idx.Val = (uint)i;
                    }

                    var order = series.GetFirstChild<C.Order>();
                    if (order is not null)
                    {
                        order.Val = (uint)i;
                    }
                }

                // 与 PDF 图表口径一致：位置-移动阻力；系列名按中英文页面本地化。
                SetSeriesName(series, isEnglish ? $"Period {i + 1} Force" : $"周期{i + 1}移动阻力");

                var posCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + i * CycleColumnSpan + PositionColumnOffset);
                var forceCol = ColumnFromNumber(TemplateFirstCycleColumnIndex + i * CycleColumnSpan + PressureColumnOffset);
                var quotedSheet = $"'{sheetName.Replace("'", "''", StringComparison.Ordinal)}'";
                var xFormula = $"{quotedSheet}!${posCol}${TemplateCycleRowStart}:${posCol}${TemplateCycleRowEnd}";
                var yFormula = $"{quotedSheet}!${forceCol}${TemplateCycleRowStart}:${forceCol}${TemplateCycleRowEnd}";

                var grid = grids[i];
                var xValues = new List<double>();
                var yValues = new List<double>();
                for (var k = 0; k < LegacyCycleRowCount; k++)
                {
                    if (!grid.HasValue[k])
                    {
                        continue;
                    }

                    xValues.Add(grid.Positions[k]);
                    yValues.Add(grid.Forces[k]);
                }

                var xRef = series.GetFirstChild<C.XValues>()?.NumberReference;
                var yRef = series.GetFirstChild<C.YValues>()?.NumberReference;
                if (xRef is not null)
                {
                    UpdateNumberReference(xRef, xFormula, xValues);
                }

                if (yRef is not null)
                {
                    UpdateNumberReference(yRef, yFormula, yValues);
                }
            }

            for (var i = seriesCount; i < seriesElements.Count; i++)
            {
                seriesElements[i].Remove();
            }

            UpdateChartAxes(chartPart, grids, seriesCount);
            chartPart.ChartSpace.Save();
        }
    }

    /// <summary>按实际有效点范围动态调整坐标轴，与 PDF 移动阻力曲线保持同一口径。</summary>
    private static void UpdateChartAxes(ChartPart chartPart, IReadOnlyList<CycleGrid> grids, int seriesCount)
    {
        var maxX = 0d;
        var maxY = 0d;
        for (var i = 0; i < seriesCount && i < grids.Count; i++)
        {
            for (var k = 0; k < LegacyCycleRowCount; k++)
            {
                if (!grids[i].HasValue[k])
                {
                    continue;
                }

                maxX = Math.Max(maxX, grids[i].Positions[k]);
                maxY = Math.Max(maxY, grids[i].Forces[k]);
            }
        }

        var (xMin, xMax, xStep) = LegacyPdfReportBuilder.ComputeAxisRange(0d, Math.Max(maxX, 1e-6), 6);
        var (yMin, yMax, yStep) = LegacyPdfReportBuilder.ComputeAxisRange(0d, Math.Max(maxY, 1e-6), 5);
        // 坐标轴定义在 plotArea 下，与 scatterChart 平级，需从图表的根元素查找。
        foreach (var axis in chartPart.ChartSpace.Descendants<C.ValueAxis>())
        {
            var isX = axis.GetFirstChild<C.AxisPosition>()?.Val?.Value == C.AxisPositionValues.Bottom;
            var min = isX ? xMin : yMin;
            var max = isX ? xMax : yMax;
            var step = isX ? xStep : yStep;
            var scaling = axis.GetFirstChild<C.Scaling>();
            if (scaling is null)
            {
                continue;
            }

            if (scaling.GetFirstChild<C.MaxAxisValue>() is { } scalingMax)
            {
                scalingMax.Val = max;
            }

            if (scaling.GetFirstChild<C.MinAxisValue>() is { } scalingMin)
            {
                scalingMin.Val = min;
            }

            if (axis.GetFirstChild<C.MajorUnit>() is { } majorUnit)
            {
                majorUnit.Val = step;
            }

            if (axis.GetFirstChild<C.MinorUnit>() is { } minorUnit)
            {
                minorUnit.Val = step / 5d;
            }
        }
    }

    private static void SetSeriesName(C.ScatterChartSeries series, string name)
    {
        var seriesText = series.GetFirstChild<C.SeriesText>();
        if (seriesText is null)
        {
            seriesText = new C.SeriesText();
            var anchor = series.GetFirstChild<C.Order>() ?? (OpenXmlElement?)series.GetFirstChild<C.Index>();
            if (anchor is not null)
            {
                series.InsertAfter(seriesText, anchor);
            }
            else
            {
                series.PrependChild(seriesText);
            }
        }

        seriesText.RemoveAllChildren();
        seriesText.Append(new C.StringReference(
            new C.Formula($"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\""),
            new C.StringCache(
                new C.PointCount { Val = 1 },
                new C.StringPoint(new C.NumericValue(name)) { Index = 0u })));
    }

    private static void NormalizeChartAxisTitles(WorksheetPart worksheetPart, bool isEnglish)
    {
        var drawingPart = worksheetPart.DrawingsPart;
        var worksheetDrawing = drawingPart?.WorksheetDrawing;
        if (drawingPart is null || worksheetDrawing is null)
        {
            return;
        }

        var changed = false;
        foreach (var text in worksheetDrawing.Descendants<DocumentFormat.OpenXml.Drawing.Text>())
        {
            var value = text.Text;
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            var normalized = value
                .Replace("功率", "移动阻力")
                .Replace("Power", "Force")
                .Replace("W", "N");
            if (isEnglish)
            {
                normalized = normalized.Replace('（', '(').Replace('）', ')');
            }

            if (!string.Equals(normalized, value, StringComparison.Ordinal))
            {
                text.Text = normalized;
                changed = true;
            }
        }

        if (changed)
        {
            worksheetDrawing.Save();
        }
    }

    private static void UpdateNumberReference(C.NumberReference numberReference, string formula, IReadOnlyList<double> values)
    {
        numberReference.Formula ??= new C.Formula();
        numberReference.Formula.Text = formula;
        var cache = numberReference.NumberingCache;
        if (cache is null)
        {
            cache = new C.NumberingCache();
            numberReference.AppendChild(cache);
        }

        cache.FormatCode ??= new C.FormatCode("General");
        cache.PointCount = new C.PointCount { Val = (uint)values.Count };
        cache.RemoveAllChildren<C.NumericPoint>();
        for (var i = 0; i < values.Count; i++)
        {
            cache.AppendChild(new C.NumericPoint
            {
                Index = (uint)i,
                NumericValue = new C.NumericValue(values[i].ToString("0.######", CultureInfo.InvariantCulture))
            });
        }
    }

    private static void UpdateLegacyPrintArea(WorkbookPart workbookPart, int maxCycles)
    {
        if (maxCycles <= TemplateCycleCount)
        {
            return;
        }

        var definedNames = workbookPart.Workbook.DefinedNames;
        if (definedNames is null)
        {
            return;
        }

        var lastColumn = ColumnFromNumber(TemplateFirstCycleColumnIndex + maxCycles * CycleColumnSpan - 1);
        foreach (var definedName in definedNames.Elements<DefinedName>())
        {
            if (!string.Equals(definedName.Name?.Value, "_xlnm.Print_Area", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = definedName.Text ?? string.Empty;
            var lastColon = text.LastIndexOf(':');
            var lastExclamation = text.LastIndexOf('!');
            if (lastColon <= lastExclamation)
            {
                continue;
            }

            var endRef = text[(lastColon + 1)..];
            var dollarParts = endRef.Split('$');
            var endRow = dollarParts.Length >= 4 ? dollarParts[^1] : LegacyPrintAreaLastRow.ToString(CultureInfo.InvariantCulture);
            definedName.Text = $"{text[..(lastColon + 1)]}${lastColumn}${endRow}";
        }
    }

    private static void EnableFullRecalculation(WorkbookPart workbookPart)
    {
        var calculationProperties = workbookPart.Workbook.CalculationProperties;
        if (calculationProperties is null)
        {
            calculationProperties = new CalculationProperties();
            workbookPart.Workbook.AppendChild(calculationProperties);
        }

        calculationProperties.FullCalculationOnLoad = true;
    }
}
