using System.Globalization;
using System.Text;
using DustEfficiencyTest.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 按 GB/T 38048.2-2021 测试记录版式生成 PDF：每种语言按每 5 个周期一页分页（第一页中文、第二页英文起），
/// 包含程序信息、电参数、周期原始数据、拉力/推力均值、能耗、称重结果与移动阻力曲线。
/// </summary>
internal static class LegacyPdfReportBuilder
{
    private static readonly string[] SeriesColors =
    {
        "#000000", "#0000FF", "#E6A700", "#00A0A0", "#800080",
        "#E53935", "#2E7D32", "#FF6F00", "#6A1B9A", "#8D6E63",
        "#1565C0", "#AD1457", "#00838F"
    };

    private const float TitleRowHeight = 9f;
    private const float RowHeight = 9f;
    private const float DataRowHeight = 8f;
    private const float ChartBoxHeight = 235f;
    private const int CyclesPerBatch = 5;

    public static byte[] Build(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> validSamples,
        DataExportService.HeaderSummary header,
        DataExportService.EnergySummary energy,
        DataExportService.WeighingSummary weighing,
        ReportHeaderInfo? reportHeader = null)
    {
        var headerInfo = reportHeader ?? ReportHeaderInfo.Default;
        QuestPDF.Settings.License = LicenseType.Community;
        var font = "SimSun";
        var cycleGroups = validSamples
            .GroupBy(s => Math.Max(1, s.CycleNumber))
            .OrderBy(g => g.Key)
            .Select(g => (CycleNumber: g.Key, AllPoints: g.ToList(), CurvePoints: g.ToList()))
            .ToList();
        var maxCycles = Math.Max(CyclesPerBatch, cycleGroups.Count);
        var grids = DataExportService.BuildCycleGrids(cycleGroups, session.PositionDecimalPlaces, maxCycles);
        var batchCount = Math.Max(1, (maxCycles + CyclesPerBatch - 1) / CyclesPerBatch);

        var document = Document.Create(container =>
        {
            foreach (var isChinese in new[] { true, false })
            {
                for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
                {
                    var startCycle = batchIndex * CyclesPerBatch;
                    var batch = Math.Min(CyclesPerBatch, maxCycles - startCycle);
                    var isFirst = batchIndex == 0;
                    var isLast = batchIndex == batchCount - 1;
                    var language = isChinese;
                    container.Page(page => ComposePage(
                        page,
                        language,
                        session,
                        header,
                        energy,
                        weighing,
                        grids,
                        font,
                        headerInfo,
                        startCycle,
                        batch,
                        isFirst,
                        isLast));
                }
            }
        });

        return document.GeneratePdf();
    }

    private static void ComposePage(
        PageDescriptor page,
        bool isChinese,
        TestSessionSummary session,
        DataExportService.HeaderSummary header,
        DataExportService.EnergySummary energy,
        DataExportService.WeighingSummary weighing,
        IReadOnlyList<DataExportService.CycleGrid> grids,
        string font,
        ReportHeaderInfo headerInfo,
        int startCycle,
        int batch,
        bool isFirst,
        bool isLast)
    {
        page.Size(PageSizes.A4);
        page.MarginLeft(42);
        page.MarginRight(42);
        page.MarginTop(58);
        page.MarginBottom(31);
        page.DefaultTextStyle(t => t.FontFamily(font).FontSize(5.4f).FontColor(Colors.Black));

        page.Content().Border(1f).BorderColor(Colors.Black).Column(col =>
        {
            if (isFirst)
            {
                ComposeTitleBlock(col, isChinese, session, headerInfo);
                ComposeProgramBlock(col, isChinese, header, session);
                ComposeElectricalBlock(col, isChinese, header);
            }

            var sectionTitle = isFirst
                ? (isChinese ? "原始数据：" : "Original data：")
                : (isChinese ? "原始数据（续）：" : "Original data (continued)：");
            ComposeSectionTitle(col, sectionTitle);
            ComposeRawHeader(col, isChinese, startCycle, batch);
            ComposeRawData(col, grids, startCycle, batch);
            ComposeAverageRows(col, grids, startCycle, batch, isChinese);

            if (isLast)
            {
                ComposeEnergyBlock(col, isChinese, energy, grids);
                ComposeWeighingBlock(col, isChinese, session, weighing);
                ComposeChartBlock(col, isChinese, grids, font);
            }
        });
    }

    private static IContainer CellBorder(this IContainer container) =>
        container.Border(0.4f).BorderColor(Colors.Black);

    private static void ComposeTitleBlock(ColumnDescriptor col, bool isChinese, TestSessionSummary session, ReportHeaderInfo headerInfo)
    {
        var companyName = isChinese
            ? headerInfo.EffectiveCompanyNameChinese
            : headerInfo.EffectiveCompanyNameEnglish;
        var title = companyName + (isChinese
            ? "\n吸尘器吸尘能力测试记录"
            : "\nVacuum cleaner dust collection performance test record");
        var labelList = new List<string>
        {
            isChinese ? "测试编号" : "Test number",
            isChinese ? "产品编号" : "Product number"
        };
        var valueList = new List<string>
        {
            isChinese
                ? headerInfo.EffectiveTestNumberChinese(session.SessionName)
                : headerInfo.EffectiveTestNumberEnglish(session.SessionName),
            headerInfo.EffectiveProductNumber
        };

        if (headerInfo.HasProductName)
        {
            labelList.Add(isChinese ? "产品名称" : "Product name");
            valueList.Add(headerInfo.EffectiveProductName);
        }

        labelList.AddRange(isChinese
            ? new[] { "测试部门", "测试标准", "测试员" }
            : new[] { "Test department", "Test criteria", "Tester" });
        valueList.AddRange(new[]
        {
            isChinese ? headerInfo.EffectiveDepartmentChinese : headerInfo.EffectiveDepartmentEnglish,
            StandardMultiTrialEvaluator.StandardName,
            headerInfo.EffectiveOperator
        });

        // 会话号标识固定写入页眉，不随“测试编号”被自定义而丢失，便于凭报表反查库内会话。
        labelList.Add(isChinese ? "会话号" : "Session ID");
        valueList.Add(session.TraceabilityText);

        col.Item().MinHeight(TitleRowHeight * labelList.Count).Row(row =>
        {
            row.RelativeItem(13).CellBorder().AlignMiddle().AlignCenter()
                .Text(title).FontSize(isChinese ? 13.5f : 11.5f).Bold().LineHeight(1.15f);

            row.RelativeItem(7).Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(3);
                    c.RelativeColumn(4);
                });
                for (var i = 0; i < labelList.Count; i++)
                {
                    table.Cell().Element(CellBorder).MinHeight(TitleRowHeight).AlignMiddle().AlignCenter()
                        .Text(labelList[i]).FontSize(5.6f);
                    table.Cell().Element(CellBorder).MinHeight(TitleRowHeight).AlignMiddle().AlignCenter()
                        .Text(valueList[i]).FontSize(5.6f);
                }
            });
        });
    }

    private static void ComposeProgramBlock(ColumnDescriptor col, bool isChinese, DataExportService.HeaderSummary header, TestSessionSummary session)
    {
        ComposeSectionTitle(col, isChinese ? "程序信息：" : "Procedural information：");

        var programName = isChinese ? "吸灰器吸灰能力测试" : "Dust collection test";
        var rows = new[]
        {
            new[]
            {
                isChinese ? "程序名称" : "Procedural name：", programName,
                isChinese ? "撒灰起点（mm）" : "Scatter dust start（mm）", PositionValueFormat.Format(header.AshSpreadStart, header.AshSpreadDecimalPlaces),
                isChinese ? "撒灰长度（mm）" : "Scatter dust length（mm）", PositionValueFormat.Format(header.AshSpreadLength, header.AshSpreadDecimalPlaces),
                isChinese ? "撒灰次数" : "Scatter dust count", header.AshSpreadCount.ToString(CultureInfo.InvariantCulture),
                isChinese ? "压灰起点（mm）" : "Press dust start（mm）", PositionValueFormat.Format(header.AshPressStart, header.AshPressDecimalPlaces)
            },
            new[]
            {
                isChinese ? "压灰长度（mm）" : "Press dust length（mm）", PositionValueFormat.Format(header.AshPressLength, header.AshPressDecimalPlaces),
                isChinese ? "压灰次数" : "Press dust count", header.AshPressCount.ToString(CultureInfo.InvariantCulture),
                isChinese ? "吸灰起点（mm）" : "Inhale dust start（mm）", PositionValueFormat.Format(header.StartPosition, session.PositionDecimalPlaces),
                isChinese ? "吸灰长度（mm）" : "Inhale dust length（mm）", PositionValueFormat.Format(header.Length, session.PositionDecimalPlaces),
                isChinese ? "吸灰次数" : "Inhale dust count", header.VacuumCount.ToString(CultureInfo.InvariantCulture)
            }
        };

        foreach (var values in rows)
        {
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    for (var i = 0; i < 10; i++)
                    {
                        c.RelativeColumn();
                    }
                });

                foreach (var value in values)
                {
                    table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                        .Text(value).FontSize(isChinese ? 5.2f : 4.2f);
                }
            });
        }
    }

    private static void ComposeElectricalBlock(ColumnDescriptor col, bool isChinese, DataExportService.HeaderSummary header)
    {
        ComposeSectionTitle(col, isChinese ? "电参数：" : "Electrical parameter：");
        var values = new[]
        {
            isChinese ? "额定电压（V）" : "Nominal voltage（V）",
            (header.AverageVoltage > 0 ? header.AverageVoltage : 220f).ToString("F2", CultureInfo.InvariantCulture),
            isChinese ? "工作频率（Hz）" : "Frequency（Hz）",
            "50",
            isChinese ? "最大输入功率（W）" : "MAX Input power（W）",
            header.MaxPower.ToString("F2", CultureInfo.InvariantCulture),
            isChinese ? "平均输入功率（W）" : "Average input power（W）",
            header.AveragePower.ToString("F2", CultureInfo.InvariantCulture),
            isChinese ? "测试电压（V）" : "Test voltage（V）",
            header.LatestVoltage.ToString("F2", CultureInfo.InvariantCulture)
        };
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < 10; i++)
                {
                    c.RelativeColumn();
                }
            });

            foreach (var value in values)
            {
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(value).FontSize(isChinese ? 5.2f : 4.2f);
            }
        });
    }

    private static void ComposeRawHeader(ColumnDescriptor col, bool isChinese, int startCycle, int batch)
    {
        // 周期标题行（每 4 列一个周期）
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < batch * 4; i++)
                {
                    c.RelativeColumn();
                }
            });

            for (var j = 0; j < batch; j++)
            {
                table.Cell().ColumnSpan(4).Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(isChinese ? $"周期：{startCycle + j + 1}" : $"Period：{startCycle + j + 1}").FontSize(5.4f);
            }
        });

        // 字段名行 + 单位行，多个周期按每批 5 个周期分表，保持 20 列等宽对齐。
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < batch * 4; i++)
                {
                    c.RelativeColumn();
                }
            });

            var headers = isChinese
                ? new[] { "时间", "位置", "功率", "移动阻力" }
                : new[] { "Time", "Location", "Power", "Force" };
            var units = new[] { "ms", "mm", "W", "N" };
            for (var j = 0; j < batch; j++)
            {
                foreach (var heading in headers)
                {
                    table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                        .Text(heading).FontSize(5f);
                }
            }

            for (var j = 0; j < batch; j++)
            {
                foreach (var unit in units)
                {
                    table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                        .Text(unit).FontSize(5f);
                }
            }
        });
    }

    private static void ComposeRawData(ColumnDescriptor col, IReadOnlyList<DataExportService.CycleGrid> grids, int startCycle, int batch)
    {
        for (var k = 0; k < 26; k++)
        {
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    for (var i = 0; i < batch * 4; i++)
                    {
                        c.RelativeColumn();
                    }
                });

                for (var j = 0; j < batch; j++)
                {
                    var gridIndex = startCycle + j;
                    if (gridIndex >= grids.Count)
                    {
                        for (var offset = 0; offset < 4; offset++)
                        {
                            table.Cell().Element(CellBorder).Height(DataRowHeight);
                        }

                        continue;
                    }

                    var grid = grids[gridIndex];
                    AddDataCell(table, FormatTimeDisplay(grid.Times[k]));
                    AddDataCell(table, grid.PositionTexts[k]);
                    AddDataCell(table, grid.PowerTexts[k]);
                    AddDataCell(table, grid.ForceTexts[k]);
                }
            });
        }
    }

    private static void AddDataCell(TableDescriptor table, string text)
    {
        table.Cell().Element(CellBorder).Height(DataRowHeight).AlignMiddle().AlignCenter()
            .Text(text).FontSize(4.8f);
    }

    private static string FormatTimeDisplay(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);

    private static void ComposeAverageRows(
        ColumnDescriptor col,
        IReadOnlyList<DataExportService.CycleGrid> grids,
        int startCycle,
        int batch,
        bool isChinese)
    {
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < batch * 4; i++)
                {
                    c.RelativeColumn();
                }
            });

            for (var j = 0; j < batch; j++)
            {
                var grid = grids[startCycle + j];
                var average = grid.AverageForce(0, 13);
                var (firstLabel, _) = DataExportService.GetForceAverageLabels(grid.FirstBlockIsPush, !isChinese);
                table.Cell().ColumnSpan(2).Element(CellBorder).MinHeight(RowHeight);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter().Text(firstLabel).FontSize(5.2f);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(FormatAverage(average)).FontSize(5f);
            }

            for (var j = 0; j < batch; j++)
            {
                var grid = grids[startCycle + j];
                var average = grid.AverageForce(13, 13);
                var (_, secondLabel) = DataExportService.GetForceAverageLabels(grid.FirstBlockIsPush, !isChinese);
                table.Cell().ColumnSpan(2).Element(CellBorder).MinHeight(RowHeight);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter().Text(secondLabel).FontSize(5.2f);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(FormatAverage(average)).FontSize(5f);
            }
        });
    }

    private static string FormatAverage(double? value) =>
        value.HasValue ? value.Value.ToString("F2", CultureInfo.InvariantCulture) : "—";

    private static void ComposeEnergyBlock(
        ColumnDescriptor col,
        bool isChinese,
        DataExportService.EnergySummary energy,
        IReadOnlyList<DataExportService.CycleGrid> grids)
    {
        ComposeSectionTitle(col, isChinese ? "能耗：" : "Energy consumption：");

        var durationCells = new string[5];
        var powerCells = new string[5];
        for (var i = 0; i < 5; i++)
        {
            if (i < energy.Cycles.Count)
            {
                durationCells[i] = energy.Cycles[i].DurationSeconds.ToString("F2", CultureInfo.InvariantCulture);
                powerCells[i] = energy.Cycles[i].AveragePower.ToString("F2", CultureInfo.InvariantCulture);
            }
            else
            {
                durationCells[i] = string.Empty;
                powerCells[i] = string.Empty;
            }
        }

        var labels1 = isChinese
            ? Enumerable.Range(1, 5).Select(i => $"累计时间{i}（s）").ToArray()
            : Enumerable.Range(1, 5).Select(i => $"Cumulative time{i}（s）").ToArray();
        var labels2 = isChinese
            ? Enumerable.Range(1, 5).Select(i => $"平均功率{i}（W）").ToArray()
            : Enumerable.Range(1, 5).Select(i => $"Average power{i}（W）").ToArray();

        ComposePairRow(col, labels1, durationCells, isChinese ? 5.2f : 4.2f);
        ComposePairRow(col, labels2, powerCells, isChinese ? 5.2f : 4.2f);

        // 总均值只统计实际存在有效点的周期，缺数据周期不按 0 计入分母。
        var pullAverages = grids
            .Select(g => g.AverageForce(0, 13))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();
        var pushAverages = grids
            .Select(g => g.AverageForce(13, 13))
            .Where(v => v.HasValue)
            .Select(v => v!.Value)
            .ToList();
        double? allPull = pullAverages.Count > 0 ? pullAverages.Average() : null;
        double? allPush = pushAverages.Count > 0 ? pushAverages.Average() : null;

        var swapTotalLabels = grids.Any(g => g.FirstBlockIsPush && g.AnyData);
        var (totalFirstLabel, totalSecondLabel) = swapTotalLabels
            ? (isChinese ? "总推力均值" : "Average push force", isChinese ? "总拉力均值" : "Average pull force")
            : (isChinese ? "总拉力均值" : "Average pull force", isChinese ? "总推力均值" : "Average push force");
        var labels3 = isChinese
            ? new[] { "吸灰总时间（s）", "平均功率（W）", "平均单位能耗（Wh/m²）", totalFirstLabel, totalSecondLabel }
            : new[] { "Total inhalation time（s）", "Average power（W）", "Average unit energy consumption（Wh/m²）", totalFirstLabel, totalSecondLabel };
        var values3 = new[]
        {
            energy.TotalDurationSeconds.ToString("F2", CultureInfo.InvariantCulture),
            energy.OverallAveragePower.ToString("F2", CultureInfo.InvariantCulture),
            energy.UnitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture),
            FormatAverage(allPull),
            FormatAverage(allPush)
        };
        ComposePairRow(col, labels3, values3, isChinese ? 5.2f : 4.2f);
    }

    private static void ComposeWeighingBlock(
        ColumnDescriptor col,
        bool isChinese,
        TestSessionSummary session,
        DataExportService.WeighingSummary weighing)
    {
        var labels = DataExportService.GetLegacyWeighingLabels(session.TestMode, !isChinese);
        ComposeSectionTitle(col, labels.SectionTitle);
        ComposePairRow(
            col,
            new[] { labels.BrushWidth, labels.DustWeight, labels.BinEmpty, labels.BinAfter, labels.Ability },
            new[]
            {
                session.BrushWidthMillimeters.ToString("F2", CultureInfo.InvariantCulture),
                weighing.DustWeightText,
                weighing.BinEmptyText,
                weighing.BinAfterText,
                weighing.AbilityText
            },
            isChinese ? 5.2f : 4.2f);
    }

    private static void ComposePairRow(ColumnDescriptor col, IReadOnlyList<string> labels, IReadOnlyList<string> values, float fontSize)
    {
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < labels.Count; i++)
                {
                    c.RelativeColumn();
                    c.RelativeColumn();
                }
            });

            for (var i = 0; i < labels.Count; i++)
            {
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(labels[i]).FontSize(fontSize);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(values[i]).FontSize(fontSize);
            }
        });
    }

    private static void ComposeSectionTitle(ColumnDescriptor col, string title)
    {
        col.Item().Element(CellBorder).MinHeight(RowHeight + 1).AlignMiddle().PaddingLeft(2)
            .Text(title).FontSize(5.6f);
    }

    private static void ComposeChartBlock(
        ColumnDescriptor col,
        bool isChinese,
        IReadOnlyList<DataExportService.CycleGrid> grids,
        string font)
    {
        var svg = BuildResistanceChartSvg(grids, font, isChinese);
        col.Item().Height(ChartBoxHeight).AlignCenter().AlignMiddle().PaddingHorizontal(6)
            .Svg(svg).FitWidth();
    }

    /// <summary>
    /// 移动阻力曲线图：横轴位置（mm）、纵轴移动阻力（N）。坐标轴按实际数据动态取整；
    /// 每个周期的拉力段/推力段各自按位置升序连成折线，不把两段首尾直接相连；
    /// 只绘制真实有效点（空行不补 0），图例只列实际存在的周期。
    /// </summary>
    internal static string BuildResistanceChartSvg(
        IReadOnlyList<DataExportService.CycleGrid> grids,
        string fontFamily,
        bool isChinese = true)
    {
        const float width = 1000f;
        const float left = 150f;
        const float top = 42f;
        const float plotWidth = 560f;
        const float plotHeight = 350f;
        const float bottom = top + plotHeight;
        const float right = left + plotWidth;

        var series = new List<(int GridIndex, List<(double X, double Y)> First, List<(double X, double Y)> Second)>();
        for (var i = 0; i < grids.Count; i++)
        {
            var grid = grids[i];
            var first = CollectBlock(grid, 0, 13);
            var second = CollectBlock(grid, 13, 13);
            if (first.Count > 0 || second.Count > 0)
            {
                series.Add((i, first, second));
            }
        }

        var allX = series.SelectMany(s => s.First.Concat(s.Second)).Select(p => p.X).ToList();
        var allY = series.SelectMany(s => s.First.Concat(s.Second)).Select(p => p.Y).ToList();
        var (xMin, xMax, xStep) = ComputeAxisRange(0d, allX.Count > 0 ? Math.Max(allX.Max(), 1e-6) : 1d, targetTicks: 6);
        var (yMin, yMax, yStep) = ComputeAxisRange(0d, allY.Count > 0 ? Math.Max(allY.Max(), 1e-6) : 1d, targetTicks: 5);

        var legendCount = Math.Max(1, series.Count);
        var height = Math.Max(470f, 42f + 55f + (legendCount - 1) * 27f + 24f);

        double MapX(double x) => left + (x - xMin) / (xMax - xMin) * plotWidth;
        double MapY(double y) => bottom - (y - yMin) / (yMax - yMin) * plotHeight;

        var sb = new StringBuilder(4096);
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(width)
          .Append("\" height=\"").Append(height).Append("\" viewBox=\"0 0 ").Append(width).Append(' ').Append(height).Append("\">");
        sb.Append("<rect x=\"0\" y=\"0\" width=\"").Append(width).Append("\" height=\"").Append(height).Append("\" fill=\"#FFFFFF\"/>");
        sb.Append("<defs><clipPath id=\"plot\"><rect x=\"").Append(F(left)).Append("\" y=\"").Append(F(top))
          .Append("\" width=\"").Append(F(plotWidth)).Append("\" height=\"").Append(F(plotHeight)).Append("\"/></clipPath></defs>");

        // 网格线（粉色）
        for (var v = xMin; v <= xMax + xStep * 1e-6; v += xStep)
        {
            var x = MapX(v);
            sb.Append("<line x1=\"").Append(F(x)).Append("\" y1=\"").Append(F(top))
              .Append("\" x2=\"").Append(F(x)).Append("\" y2=\"").Append(F(bottom))
              .Append("\" stroke=\"#FF99CC\" stroke-width=\"1\"/>");
        }

        for (var v = yMin; v <= yMax + yStep * 1e-6; v += yStep)
        {
            var y = MapY(v);
            sb.Append("<line x1=\"").Append(F(left)).Append("\" y1=\"").Append(F(y))
              .Append("\" x2=\"").Append(F(right)).Append("\" y2=\"").Append(F(y))
              .Append("\" stroke=\"#FF99CC\" stroke-width=\"1\"/>");
        }

        // 坐标轴
        sb.Append("<line x1=\"").Append(F(left)).Append("\" y1=\"").Append(F(bottom))
          .Append("\" x2=\"").Append(F(right)).Append("\" y2=\"").Append(F(bottom))
          .Append("\" stroke=\"#000000\" stroke-width=\"1.4\"/>");
        sb.Append("<line x1=\"").Append(F(left)).Append("\" y1=\"").Append(F(top))
          .Append("\" x2=\"").Append(F(left)).Append("\" y2=\"").Append(F(bottom))
          .Append("\" stroke=\"#000000\" stroke-width=\"1.4\"/>");

        // 刻度标签
        for (var v = xMin; v <= xMax + xStep * 1e-6; v += xStep)
        {
            var x = MapX(v);
            sb.Append("<line x1=\"").Append(F(x)).Append("\" y1=\"").Append(F(bottom))
              .Append("\" x2=\"").Append(F(x)).Append("\" y2=\"").Append(F(bottom + 5))
              .Append("\" stroke=\"#000000\" stroke-width=\"1\"/>");
            sb.Append("<text x=\"").Append(F(x)).Append("\" y=\"").Append(F(bottom + 20))
              .Append("\" text-anchor=\"middle\" font-family=\"Arial\" font-weight=\"bold\" font-size=\"13\" fill=\"#000000\">")
              .Append(F(v)).Append("</text>");
        }

        for (var v = yMin; v <= yMax + yStep * 1e-6; v += yStep)
        {
            var y = MapY(v);
            sb.Append("<text x=\"").Append(F(left - 10)).Append("\" y=\"").Append(F(y + 4))
              .Append("\" text-anchor=\"end\" font-family=\"Arial\" font-weight=\"bold\" font-size=\"13\" fill=\"#000000\">")
              .Append(F(v)).Append("</text>");
        }

        // 轴标题（按中英文页面本地化）
        sb.Append("<text x=\"").Append(F(left)).Append("\" y=\"").Append(F(top - 12))
          .Append("\" text-anchor=\"start\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"16\" fill=\"#000000\">")
          .Append(isChinese ? "移动阻力（N）" : "Resistance (N)").Append("</text>");
        sb.Append("<text x=\"").Append(F(right + 12)).Append("\" y=\"").Append(F(bottom + 18))
          .Append("\" text-anchor=\"start\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"16\" fill=\"#000000\">")
          .Append(isChinese ? "位置（mm）" : "Location (mm)").Append("</text>");

        // 数据系列：每个周期的拉力段、推力段各自一条折线
        sb.Append("<g clip-path=\"url(#plot)\">");
        for (var s = 0; s < series.Count; s++)
        {
            var item = series[s];
            var color = SeriesColors[s % SeriesColors.Length];
            AppendBlockSeries(sb, item.First, color, s, MapX, MapY);
            AppendBlockSeries(sb, item.Second, color, s, MapX, MapY);
        }

        sb.Append("</g>");

        // 图例（右侧竖排，只列实际周期）
        var legendX = right + 24f;
        var legendY = top + 55f;
        for (var s = 0; s < series.Count; s++)
        {
            var color = SeriesColors[s % SeriesColors.Length];
            var y = legendY + s * 27f;
            sb.Append("<line x1=\"").Append(F(legendX)).Append("\" y1=\"").Append(F(y))
              .Append("\" x2=\"").Append(F(legendX + 34)).Append("\" y2=\"").Append(F(y))
              .Append("\" stroke=\"").Append(color).Append("\" stroke-width=\"2.2\"/>");
            AppendMarker(sb, s, legendX + 17, y, color);
            var period = series[s].GridIndex + 1;
            sb.Append("<text x=\"").Append(F(legendX + 42)).Append("\" y=\"").Append(F(y + 5))
              .Append("\" font-family=\"").Append(EscapeSvg(fontFamily))
              .Append("\" font-size=\"13\" fill=\"#000000\">")
              .Append(isChinese ? $"周期{period}移动阻力" : $"Period {period} Resistance").Append("</text>");
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static List<(double X, double Y)> CollectBlock(DataExportService.CycleGrid grid, int start, int count)
    {
        var points = new List<(double X, double Y)>();
        for (var i = start; i < start + count && i < grid.HasValue.Length; i++)
        {
            if (grid.HasValue[i])
            {
                points.Add((grid.Positions[i], grid.Forces[i]));
            }
        }

        points.Sort((a, b) => a.X.CompareTo(b.X));
        return points;
    }

    private static void AppendBlockSeries(
        StringBuilder sb,
        List<(double X, double Y)> points,
        string color,
        int seriesIndex,
        Func<double, double> mapX,
        Func<double, double> mapY)
    {
        if (points.Count == 0)
        {
            return;
        }

        if (points.Count > 1)
        {
            sb.Append("<polyline fill=\"none\" stroke=\"").Append(color)
              .Append("\" stroke-width=\"2.2\" points=\"");
            for (var k = 0; k < points.Count; k++)
            {
                if (k > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(F(mapX(points[k].X))).Append(',').Append(F(mapY(points[k].Y)));
            }

            sb.Append("\"/>");
        }

        for (var k = 0; k < points.Count; k++)
        {
            AppendMarker(sb, seriesIndex, mapX(points[k].X), mapY(points[k].Y), color);
        }
    }

    internal static (double Min, double Max, double Step) ComputeAxisRange(double dataMin, double dataMax, int targetTicks)
    {
        if (dataMax - dataMin < 1e-9)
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

    private static void AppendMarker(StringBuilder sb, int seriesIndex, double x, double y, string color)
    {
        const float r = 3.6f;
        switch (seriesIndex % 5)
        {
            case 0:
                sb.Append("<rect x=\"").Append(F(x - r)).Append("\" y=\"").Append(F(y - r))
                  .Append("\" width=\"").Append(F(r * 2)).Append("\" height=\"").Append(F(r * 2))
                  .Append("\" fill=\"").Append(color).Append("\" stroke=\"#000000\" stroke-width=\"0.6\"/>");
                break;
            case 1:
                sb.Append("<polygon points=\"")
                  .Append(F(x)).Append(',').Append(F(y - r * 1.35)).Append(' ')
                  .Append(F(x + r * 1.35)).Append(',').Append(F(y)).Append(' ')
                  .Append(F(x)).Append(',').Append(F(y + r * 1.35)).Append(' ')
                  .Append(F(x - r * 1.35)).Append(',').Append(F(y))
                  .Append("\" fill=\"").Append(color).Append("\" stroke=\"#000000\" stroke-width=\"0.6\"/>");
                break;
            case 2:
                sb.Append("<polygon points=\"")
                  .Append(F(x)).Append(',').Append(F(y - r * 1.4)).Append(' ')
                  .Append(F(x + r * 1.3)).Append(',').Append(F(y + r)).Append(' ')
                  .Append(F(x - r * 1.3)).Append(',').Append(F(y + r))
                  .Append("\" fill=\"").Append(color).Append("\" stroke=\"#000000\" stroke-width=\"0.6\"/>");
                break;
            case 3:
                sb.Append("<path d=\"M").Append(F(x - r)).Append(' ').Append(F(y - r))
                  .Append(" L").Append(F(x + r)).Append(' ').Append(F(y + r))
                  .Append(" M").Append(F(x + r)).Append(' ').Append(F(y - r))
                  .Append(" L").Append(F(x - r)).Append(' ').Append(F(y + r))
                  .Append("\" stroke=\"").Append(color).Append("\" stroke-width=\"2\" fill=\"none\"/>");
                break;
            default:
                sb.Append("<rect x=\"").Append(F(x - r)).Append("\" y=\"").Append(F(y - r))
                  .Append("\" width=\"").Append(F(r * 2)).Append("\" height=\"").Append(F(r * 2))
                  .Append("\" fill=\"").Append(color).Append("\" stroke=\"#000000\" stroke-width=\"0.6\"/>");
                break;
        }
    }

    private static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string EscapeSvg(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
}
