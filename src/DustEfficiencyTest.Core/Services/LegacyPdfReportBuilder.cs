using System.Globalization;
using System.Text;
using DustEfficiencyTest.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 按 GB/T 38048.2-2021 测试记录版式生成 PDF：第一页中文、第二页英文，
/// 包含程序信息、电参数、5 个周期原始数据、拉力/推力均值、能耗、地毯吸尘能力与功率曲线。
/// </summary>
internal static class LegacyPdfReportBuilder
{
    private static readonly string[] SeriesColors =
    {
        "#000000", "#0000FF", "#FFFF00", "#00FFFF", "#800080",
        "#E53935", "#2E7D32", "#FF6F00", "#6A1B9A", "#8D6E63"
    };

    private const float TitleRowHeight = 9f;
    private const float RowHeight = 9f;
    private const float DataRowHeight = 8f;
    private const float ChartBoxHeight = 235f;

    public static byte[] Build(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> validSamples,
        DataExportService.HeaderSummary header,
        DataExportService.EnergySummary energy,
        DustCleaningResult calculation,
        float dustWeight,
        float binEmpty,
        float binAfter,
        ReportHeaderInfo? reportHeader = null)
    {
        var headerInfo = reportHeader ?? ReportHeaderInfo.Default;
        PdfReportBuilder.Configure();
        var font = "SimSun";
        var cycleGroups = validSamples
            .GroupBy(s => Math.Max(1, s.CycleNumber))
            .OrderBy(g => g.Key)
            .Select(g => (CycleNumber: g.Key, AllPoints: g.ToList(), CurvePoints: g.ToList()))
            .ToList();
        var maxCycles = Math.Max(5, cycleGroups.Count);
        var grids = DataExportService.BuildCycleGrids(cycleGroups, session.PositionDecimalPlaces, maxCycles);

        var document = Document.Create(container =>
        {
            container.Page(page => ComposePage(page, true, session, header, energy, grids, calculation, dustWeight, binEmpty, binAfter, maxCycles, font, headerInfo));
            container.Page(page => ComposePage(page, false, session, header, energy, grids, calculation, dustWeight, binEmpty, binAfter, maxCycles, font, headerInfo));
        });

        return document.GeneratePdf();
    }

    private static void ComposePage(
        PageDescriptor page,
        bool isChinese,
        TestSessionSummary session,
        DataExportService.HeaderSummary header,
        DataExportService.EnergySummary energy,
        IReadOnlyList<DataExportService.CycleGrid> grids,
        DustCleaningResult calculation,
        float dustWeight,
        float binEmpty,
        float binAfter,
        int maxCycles,
        string font,
        ReportHeaderInfo headerInfo)
    {
        page.Size(PageSizes.A4);
        page.MarginLeft(42);
        page.MarginRight(42);
        page.MarginTop(58);
        page.MarginBottom(31);
        page.DefaultTextStyle(t => t.FontFamily(font).FontSize(5.4f).FontColor(Colors.Black));

        page.Content().Border(1f).BorderColor(Colors.Black).Column(col =>
        {
            ComposeTitleBlock(col, isChinese, session, headerInfo);
            ComposeProgramBlock(col, isChinese, header, session);
            ComposeElectricalBlock(col, isChinese, header);
            ComposeSectionTitle(col, isChinese ? "原始数据：" : "Original data：");
            for (var startCycle = 0; startCycle < maxCycles; startCycle += 5)
            {
                var batch = Math.Min(5, maxCycles - startCycle);
                ComposeRawHeader(col, isChinese, startCycle, batch);
                ComposeRawData(col, grids, startCycle, batch);
                ComposeAverageRows(col, grids, startCycle, batch, isChinese);
            }
            ComposeEnergyBlock(col, isChinese, energy, grids, maxCycles);
            ComposeWeighingBlock(col, isChinese, session, calculation, dustWeight, binEmpty, binAfter, maxCycles);
            ComposeChartBlock(col, isChinese, grids, maxCycles, font);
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
            isChinese ? "工作频率（HZ）" : "Frequency（HZ）",
            "50",
            isChinese ? "最大输入功率（W）" : "MAX Input power（W）",
            header.MaxPower.ToString("F2", CultureInfo.InvariantCulture),
            isChinese ? "额定功率 （W）" : "Nominal power （W）",
            header.AveragePower.ToString("F2", CultureInfo.InvariantCulture),
            isChinese ? "测试电压（V） " : "Test voltage（V） ",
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
        var pullLabel = isChinese ? "拉力均值" : "Average pull force";
        var pushLabel = isChinese ? "推力均值" : "Average push force";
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
                var grid = grids[Math.Min(startCycle + j, grids.Count - 1)];
                var average = grid.Forces.Take(13).Average();
                table.Cell().ColumnSpan(2).Element(CellBorder).MinHeight(RowHeight);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter().Text(pullLabel).FontSize(5.2f);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(average.ToString("F2", CultureInfo.InvariantCulture)).FontSize(5f);
            }

            for (var j = 0; j < batch; j++)
            {
                var grid = grids[Math.Min(startCycle + j, grids.Count - 1)];
                var average = grid.Forces.Skip(13).Take(13).Average();
                table.Cell().ColumnSpan(2).Element(CellBorder).MinHeight(RowHeight);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter().Text(pushLabel).FontSize(5.2f);
                table.Cell().Element(CellBorder).MinHeight(RowHeight).AlignMiddle().AlignCenter()
                    .Text(average.ToString("F2", CultureInfo.InvariantCulture)).FontSize(5f);
            }
        });
    }

    private static void ComposeEnergyBlock(
        ColumnDescriptor col,
        bool isChinese,
        DataExportService.EnergySummary energy,
        IReadOnlyList<DataExportService.CycleGrid> grids,
        int maxCycles)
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
                durationCells[i] = "0.00";
                powerCells[i] = "0.00";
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

        var allPull = 0d;
        var allPush = 0d;
        var cycleCount = Math.Max(5, maxCycles);
        for (var j = 0; j < cycleCount; j++)
        {
            var grid = j < grids.Count ? grids[j] : grids[^1];
            allPull += grid.Forces.Take(13).Average();
            allPush += grid.Forces.Skip(13).Take(13).Average();
        }

        allPull /= cycleCount;
        allPush /= cycleCount;

        var labels3 = isChinese
            ? new[] { "吸灰总时间（s）", "平均功率（W）", "平均单位能耗（Wh/m²）", "总拉力均值", "总推力均值" }
            : new[] { "Total inhalation time（s）", "Average power（W）", "Average unit energy consumption（Wh/m²）", "Average pull force", "Average push force" };
        var values3 = new[]
        {
            energy.TotalDurationSeconds.ToString("F2", CultureInfo.InvariantCulture),
            energy.OverallAveragePower.ToString("F2", CultureInfo.InvariantCulture),
            energy.UnitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture),
            allPull.ToString("F2", CultureInfo.InvariantCulture),
            allPush.ToString("F2", CultureInfo.InvariantCulture)
        };
        ComposePairRow(col, labels3, values3, isChinese ? 5.2f : 4.2f);
    }

    private static void ComposeWeighingBlock(
        ColumnDescriptor col,
        bool isChinese,
        TestSessionSummary session,
        DustCleaningResult calculation,
        float dustWeight,
        float binEmpty,
        float binAfter,
        int maxCycles)
    {
        var labels = DataExportService.GetLegacyWeighingLabels(session.TestMode, !isChinese);
        ComposeSectionTitle(col, labels.SectionTitle);
        ComposePairRow(
            col,
            new[] { labels.BrushWidth, labels.DustWeight, labels.BinEmpty, labels.BinAfter, labels.Ability },
            new[]
            {
                session.BrushWidthMillimeters.ToString("F2", CultureInfo.InvariantCulture),
                dustWeight.ToString("F2", CultureInfo.InvariantCulture),
                binEmpty.ToString("F2", CultureInfo.InvariantCulture),
                binAfter.ToString("F2", CultureInfo.InvariantCulture),
                calculation.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture)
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
        int maxCycles,
        string font)
    {
        var svg = BuildPowerChartSvg(grids, maxCycles, font, isChinese);
        col.Item().Height(ChartBoxHeight).AlignCenter().AlignMiddle().PaddingHorizontal(6)
            .Svg(svg).FitWidth();
    }

    /// <summary>
    /// 旧版功率曲线图：横轴位置（0~700 mm），纵轴功率（600~2400 W），5 个周期各一条曲线，
    /// 粉色网格线，右侧图例；中文页轴标题为「功率（W）」「位置（mm）」、图例「周期N功率」，
    /// 英文页为「Power (W)」「Location (mm)」、图例「Period N Power」。
    /// </summary>
    internal static string BuildPowerChartSvg(
        IReadOnlyList<DataExportService.CycleGrid> grids,
        int maxCycles,
        string fontFamily,
        bool isChinese = true)
    {
        const float width = 1000f;
        var seriesCount = Math.Max(5, maxCycles);
        var height = Math.Max(470f, 42f + 55f + (seriesCount - 1) * 27f + 24f);
        const float left = 150f;
        const float top = 42f;
        const float plotWidth = 560f;
        const float plotHeight = 350f;
        const float bottom = top + plotHeight;
        const float right = left + plotWidth;

        const double xMin = 0, xMax = 700, xStep = 100;
        const double yMin = 600, yMax = 2400, yStep = 200;

        double MapX(double x) => left + (x - xMin) / (xMax - xMin) * plotWidth;
        double MapY(double y) => bottom - (y - yMin) / (yMax - yMin) * plotHeight;

        var sb = new StringBuilder(4096);
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(width)
          .Append("\" height=\"").Append(height).Append("\" viewBox=\"0 0 ").Append(width).Append(' ').Append(height).Append("\">");
        sb.Append("<rect x=\"0\" y=\"0\" width=\"").Append(width).Append("\" height=\"").Append(height).Append("\" fill=\"#FFFFFF\"/>");
        sb.Append("<defs><clipPath id=\"plot\"><rect x=\"").Append(F(left)).Append("\" y=\"").Append(F(top))
          .Append("\" width=\"").Append(F(plotWidth)).Append("\" height=\"").Append(F(plotHeight)).Append("\"/></clipPath></defs>");

        // 网格线（粉色）
        for (var v = xMin; v <= xMax + 0.01; v += xStep)
        {
            var x = MapX(v);
            sb.Append("<line x1=\"").Append(F(x)).Append("\" y1=\"").Append(F(top))
              .Append("\" x2=\"").Append(F(x)).Append("\" y2=\"").Append(F(bottom))
              .Append("\" stroke=\"#FF99CC\" stroke-width=\"1\"/>");
        }

        for (var v = yMin; v <= yMax + 0.01; v += yStep)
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
        for (var v = xMin; v <= xMax + 0.01; v += xStep)
        {
            var x = MapX(v);
            sb.Append("<line x1=\"").Append(F(x)).Append("\" y1=\"").Append(F(bottom))
              .Append("\" x2=\"").Append(F(x)).Append("\" y2=\"").Append(F(bottom + 5))
              .Append("\" stroke=\"#000000\" stroke-width=\"1\"/>");
            sb.Append("<text x=\"").Append(F(x)).Append("\" y=\"").Append(F(bottom + 20))
              .Append("\" text-anchor=\"middle\" font-family=\"Arial\" font-weight=\"bold\" font-size=\"13\" fill=\"#000000\">")
              .Append(F(v)).Append("</text>");
        }

        for (var v = yMin; v <= yMax + 0.01; v += yStep)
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
          .Append(isChinese ? "功率（W）" : "Power (W)").Append("</text>");
        sb.Append("<text x=\"").Append(F(right + 12)).Append("\" y=\"").Append(F(bottom + 18))
          .Append("\" text-anchor=\"start\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"16\" fill=\"#000000\">")
          .Append(isChinese ? "位置（mm）" : "Location (mm)").Append("</text>");

        // 数据系列（与旧版图表一致：取原始数据第 16~38 行，位置为 X、功率为 Y）
        sb.Append("<g clip-path=\"url(#plot)\">");
        for (var i = 0; i < seriesCount; i++)
        {
            var grid = i < grids.Count ? grids[i] : grids[^1];
            var color = SeriesColors[i % SeriesColors.Length];
            var points = new List<(double X, double Y)>();
            for (var k = 0; k < 23; k++)
            {
                points.Add((grid.Positions[k], grid.Powers[k]));
            }

            sb.Append("<polyline fill=\"none\" stroke=\"").Append(color)
              .Append("\" stroke-width=\"2.2\" points=\"");
            for (var k = 0; k < points.Count; k++)
            {
                if (k > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(F(MapX(points[k].X))).Append(',').Append(F(MapY(points[k].Y)));
            }

            sb.Append("\"/>");
            for (var k = 0; k < points.Count; k++)
            {
                AppendMarker(sb, i, MapX(points[k].X), MapY(points[k].Y), color);
            }
        }

        sb.Append("</g>");

        // 图例（右侧竖排）
        var legendX = right + 24f;
        var legendY = top + 55f;
        for (var i = 0; i < seriesCount; i++)
        {
            var color = SeriesColors[i % SeriesColors.Length];
            var y = legendY + i * 27f;
            sb.Append("<line x1=\"").Append(F(legendX)).Append("\" y1=\"").Append(F(y))
              .Append("\" x2=\"").Append(F(legendX + 34)).Append("\" y2=\"").Append(F(y))
              .Append("\" stroke=\"").Append(color).Append("\" stroke-width=\"2.2\"/>");
            AppendMarker(sb, i, legendX + 17, y, color);
            sb.Append("<text x=\"").Append(F(legendX + 42)).Append("\" y=\"").Append(F(y + 5))
              .Append("\" font-family=\"").Append(EscapeSvg(fontFamily))
              .Append("\" font-size=\"13\" fill=\"#000000\">")
              .Append(isChinese ? "周期" : "Period ").Append(i + 1)
              .Append(isChinese ? "功率" : " Power").Append("</text>");
        }

        sb.Append("</svg>");
        return sb.ToString();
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
