using System.Globalization;
using DustEfficiencyTest.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DustEfficiencyTest.Core.Services;

/// <summary>
/// 生成与 Excel 报表内容一致的 PDF 报表（吸灰器吸灰能力测试记录、程序/电参数、周期能耗、称重结果、原始数据明细）。
/// </summary>
internal static class PdfReportBuilder
{
    private static readonly Lazy<string> ResolvedFont = new(ResolveFontFamily);

    /// <summary>
    /// 原始数据明细各列相对宽度（与 <see cref="GetRawDetailHeaders"/> 一一对应）：
    /// 「本次相对时间 (ms)」表头较长，原来权重 0.9 时会折成两行，这里加宽到 1.9；
    /// 「采集时间」需要完整显示 yyyy-MM-dd HH:mm:ss.fff，占最大权重。
    /// </summary>
    private static readonly float[] RawDetailColumnWeights =
    {
        0.75f, 3.4f, 1.9f, 0.95f, 1f, 1f, 1.05f, 0.85f, 0.85f, 0.85f
    };

    /// <summary>
    /// 移动阻力曲线各周期的线条颜色：前 5 个周期沿用 Excel 模板图表的色系（黑/蓝/黄/青/紫），
    /// 并适当提高黄色、青色的可读性；周期 6~10 使用扩展色。
    /// </summary>
    private static readonly string[] CycleSeriesColors =
    {
        "#000000",
        "#0000FF",
        "#E6A700",
        "#00A0A0",
        "#800080",
        "#E53935",
        "#2E7D32",
        "#FF6F00",
        "#6A1B9A",
        "#8D6E63"
    };

    private const int SvgWidth = 1000;
    private const int SvgHeight = 520;
    private const int MaxLegendRowsPerColumn = 12;

    public static void Configure()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static byte[] Build(
        TestSessionSummary session,
        IReadOnlyList<MeasurementSample> validSamples,
        int totalSampleCount,
        DataExportService.HeaderSummary header,
        DataExportService.EnergySummary energy,
        string[] weighingTexts,
        DustCleaningResult calculation,
        (string SectionTitle, string Step1Title, string Step2Title, string Step3Title, string AbilityTitle) titles,
        ReportHeaderInfo? reportHeader = null)
    {
        var headerInfo = reportHeader ?? ReportHeaderInfo.Default;
        Configure();
        var font = ResolvedFont.Value;

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(20);
                page.DefaultTextStyle(t => t.FontFamily(font).FontSize(8.5f).FontColor(Colors.Black));
                page.Content().Column(col =>
                {
                    ComposeTitle(col, headerInfo);
                    ComposeSessionInfo(col, session, headerInfo);
                    ComposeProgramInfo(col, header, session.PositionDecimalPlaces);
                    ComposeElectricalInfo(col, header);
                    ComposeCyclesSummary(col, energy);
                    ComposeResistanceChart(col, validSamples);
                    ComposeEnergyAndWeighing(col, session, energy, weighingTexts, calculation, titles);
                    ComposeRawDetails(col, validSamples, totalSampleCount, session.PositionDecimalPlaces);
                });
                page.Footer().AlignCenter().Text(text =>
                {
                    text.DefaultTextStyle(t => t.FontSize(8).FontColor(Colors.Grey.Darken1));
                    text.Span($"{session.SessionName}  ·  第 ");
                    text.CurrentPageNumber();
                    text.Span(" / ");
                    text.TotalPages();
                    text.Span(" 页");
                });
            });
        });

        return document.GeneratePdf();
    }

    private static void ComposeTitle(ColumnDescriptor col, ReportHeaderInfo headerInfo)
    {
        col.Item().PaddingBottom(8).AlignCenter()
            .Text($"{headerInfo.EffectiveCompanyNameChinese}\n吸灰器吸灰能力测试记录")
            .FontSize(16).Bold();
    }

    private static void ComposeSessionInfo(ColumnDescriptor col, TestSessionSummary session, ReportHeaderInfo headerInfo)
    {
        col.Item().PaddingBottom(6).Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.RelativeColumn();
                c.RelativeColumn();
                c.RelativeColumn();
            });
            InfoCell(table, "测试编号", headerInfo.EffectiveTestNumberChinese(session.SessionName));
            InfoCell(table, "产品编号", headerInfo.EffectiveProductNumber);
            InfoCell(table, "产品名称", headerInfo.HasProductName ? headerInfo.EffectiveProductName : "—");
            InfoCell(table, "测试部门", headerInfo.EffectiveDepartmentChinese);
            InfoCell(table, "测试标准", StandardMultiTrialEvaluator.StandardName);
            InfoCell(table, "测试员", headerInfo.EffectiveOperator);
            InfoCell(table, "采样间隔", $"{session.SampleIntervalMs} ms");
            InfoCell(table, "开始时间", session.StartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            InfoCell(table, "结束时间", session.EndTime.HasValue
                ? session.EndTime.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : "—");
        });
    }

    /// <summary>程序信息表格的三行（与 Excel 模板 D8~T9 一致：三组起点/长度按各自小数位，次数各自独立读取）。</summary>
    internal static IReadOnlyList<string[]> BuildProgramInfoRows(
        DataExportService.HeaderSummary h,
        int positionDecimalPlaces = 0) => new[]
    {
        new[]
        {
            "撒灰",
            PositionValueFormat.Format(h.AshSpreadStart, h.AshSpreadDecimalPlaces),
            PositionValueFormat.Format(h.AshSpreadLength, h.AshSpreadDecimalPlaces),
            h.AshSpreadCount.ToString(CultureInfo.InvariantCulture)
        },
        new[]
        {
            "压灰",
            PositionValueFormat.Format(h.AshPressStart, h.AshPressDecimalPlaces),
            PositionValueFormat.Format(h.AshPressLength, h.AshPressDecimalPlaces),
            h.AshPressCount.ToString(CultureInfo.InvariantCulture)
        },
        new[]
        {
            "吸灰",
            PositionValueFormat.Format(h.StartPosition, positionDecimalPlaces),
            PositionValueFormat.Format(h.Length, positionDecimalPlaces),
            h.VacuumCount.ToString(CultureInfo.InvariantCulture)
        }
    };

    internal static string[] ElectricalHeaders => new[]
    {
        "额定电压（V）", "工作频率（Hz）", "最大输入功率（W）", "额定功率（W）", "测试电压（V）"
    };

    private static void ComposeProgramInfo(ColumnDescriptor col, DataExportService.HeaderSummary h, int positionDecimalPlaces)
    {
        SectionTitle(col, "程序信息：");
        TableGrid(col, headers: new[] { "项目", "起点（mm）", "长度（mm）", "次数" }, BuildProgramInfoRows(h, positionDecimalPlaces));
    }

    private static void ComposeElectricalInfo(ColumnDescriptor col, DataExportService.HeaderSummary h)
    {
        SectionTitle(col, "电参数：");
        TableGrid(col, headers: ElectricalHeaders, rows: new[]
        {
            new[]
            {
                (h.AverageVoltage > 0 ? h.AverageVoltage : 220f).ToString("F2", CultureInfo.InvariantCulture),
                "50",
                h.MaxPower.ToString("F2", CultureInfo.InvariantCulture),
                h.AveragePower.ToString("F2", CultureInfo.InvariantCulture),
                h.LatestVoltage.ToString("F2", CultureInfo.InvariantCulture)
            }
        });
    }

    private static void ComposeCyclesSummary(ColumnDescriptor col, DataExportService.EnergySummary energy)
    {
        SectionTitle(col, "周期明细：");
        if (energy.Cycles.Count == 0)
        {
            col.Item().PaddingBottom(6).Text("无有效周期数据。").FontColor(Colors.Grey.Darken1);
            return;
        }

        var rows = energy.Cycles
            .Select(c => new[]
            {
                $"周期：{c.CycleNumber}",
                c.PointCount.ToString(CultureInfo.InvariantCulture),
                c.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture),
                c.AveragePower.ToString("F2", CultureInfo.InvariantCulture)
            })
            .ToList();
        TableGrid(col, headers: new[] { "周期", "有效采样点", "累计时间（s）", "平均功率（W）" }, rows);
    }

    /// <summary>
    /// 移动阻力曲线图：横轴为位置（mm），纵轴为移动阻力（N），每个周期一条折线并带数据点标记，
    /// 与 Excel 报表中的散点图（周期N移动阻力）口径一致。使用矢量 SVG 渲染，字体与正文保持一致。
    /// </summary>
    private static void ComposeResistanceChart(ColumnDescriptor col, IReadOnlyList<MeasurementSample> validSamples)
    {
        if (validSamples.Count == 0)
        {
            SectionTitle(col, "移动阻力曲线：");
            col.Item().PaddingBottom(6).Text("无有效采样数据。").FontColor(Colors.Grey.Darken1);
            return;
        }

        var svg = BuildResistanceChartSvg(validSamples);
        // 标题与图表放在同一个不可拆分块中，避免标题落在上一页页尾、图表跑到下一页
        col.Item().ShowEntire().Column(inner =>
        {
            SectionTitle(inner, "移动阻力曲线：");
            inner.Item().PaddingBottom(8).Svg(svg).FitWidth();
        });
    }

    /// <summary>
    /// 原始数据明细表的列头（与 Excel 明细相比不包含「采集次数」「触发」「电子秤 (串口)」）。
    /// </summary>
    internal static string[] GetRawDetailHeaders() => new[]
    {
        "周期",
        "采集时间",
        "本次相对时间 (ms)",
        "距离",
        "起始位置",
        "结束位置",
        "移动阻力",
        "电压",
        "电流",
        "功率"
    };

    internal static string BuildResistanceChartSvg(IReadOnlyList<MeasurementSample> validSamples)
    {
        var fontFamily = ResolvedFont.Value;
        var series = validSamples
            .GroupBy(s => Math.Max(1, s.CycleNumber))
            .OrderBy(g => g.Key)
            .Select((g, index) => new
            {
                CycleNumber = g.Key,
                Color = CycleSeriesColors[index % CycleSeriesColors.Length],
                // 横轴是位置：一个周期是往返行程，按采样顺序连线会在图上折返重叠，
                // 这里按位置升序排序后再连线，每个周期呈现为一条平滑的「移动阻力-位置」曲线。
                Points = g.OrderBy(p => p.Distance)
                    .ThenBy(p => p.SampleIndex)
                    .Select(p => (X: (double)p.Distance, Y: (double)p.Pressure))
                    .ToList()
            })
            .Where(s => s.Points.Count > 0)
            .ToList();

        const float left = 70f;
        const float top = 34f;
        const float plotWidth = 640f;
        const float plotHeight = 400f;
        const float bottom = top + plotHeight;
        const float right = left + plotWidth;

        var allX = series.SelectMany(s => s.Points.Select(p => p.X)).ToList();
        var allY = series.SelectMany(s => s.Points.Select(p => p.Y)).ToList();

        var xMin = allX.Min();
        var xMax = allX.Max();
        if (Math.Abs(xMax - xMin) < 1e-6)
        {
            xMin -= 1;
            xMax += 1;
        }

        var (xMinNice, xMaxNice, xStep) = NiceAxis(xMin, xMax, targetTicks: 8);
        var yMinRaw = Math.Min(0.0, allY.Min());
        var yMaxRaw = allY.Max();
        if (yMaxRaw - yMinRaw < 1e-6)
        {
            yMaxRaw = yMinRaw + 1;
        }

        var (yMinNice, yMaxNice, yStep) = NiceAxis(yMinRaw, yMaxRaw, targetTicks: 6);

        double MapX(double x) => left + (x - xMinNice) / (xMaxNice - xMinNice) * plotWidth;
        double MapY(double y) => bottom - (y - yMinNice) / (yMaxNice - yMinNice) * plotHeight;

        var sb = new System.Text.StringBuilder(4096);
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"")
          .Append(SvgWidth).Append("\" height=\"").Append(SvgHeight)
          .Append("\" viewBox=\"0 0 ").Append(SvgWidth).Append(' ').Append(SvgHeight).Append("\">");
        sb.Append("<rect x=\"0\" y=\"0\" width=\"").Append(SvgWidth).Append("\" height=\"").Append(SvgHeight)
          .Append("\" fill=\"#FFFFFF\"/>");

        // 标题
        sb.Append("<text x=\"").Append(F2(left + plotWidth / 2))
          .Append("\" y=\"20\" text-anchor=\"middle\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"15\" font-weight=\"bold\" fill=\"#000000\">移动阻力曲线（N）</text>");

        // 网格线与 Y 轴刻度
        for (var v = yMinNice; v <= yMaxNice + yStep * 0.1; v += yStep)
        {
            var y = MapY(v);
            sb.Append("<line x1=\"").Append(F2(left)).Append("\" y1=\"").Append(F2(y))
              .Append("\" x2=\"").Append(F2(right)).Append("\" y2=\"").Append(F2(y))
              .Append("\" stroke=\"#CCCCCC\" stroke-width=\"0.8\"/>");
            sb.Append("<text x=\"").Append(F2(left - 8)).Append("\" y=\"").Append(F2(y + 4))
              .Append("\" text-anchor=\"end\" font-family=\"").Append(EscapeSvg(fontFamily))
              .Append("\" font-size=\"11\" fill=\"#333333\">").Append(F2(v)).Append("</text>");
        }

        // X 轴刻度
        for (var v = xMinNice; v <= xMaxNice + xStep * 0.1; v += xStep)
        {
            var x = MapX(v);
            sb.Append("<line x1=\"").Append(F2(x)).Append("\" y1=\"").Append(F2(bottom))
              .Append("\" x2=\"").Append(F2(x)).Append("\" y2=\"").Append(F2(bottom + 5))
              .Append("\" stroke=\"#666666\" stroke-width=\"0.8\"/>");
            sb.Append("<text x=\"").Append(F2(x)).Append("\" y=\"").Append(F2(bottom + 19))
              .Append("\" text-anchor=\"middle\" font-family=\"").Append(EscapeSvg(fontFamily))
              .Append("\" font-size=\"11\" fill=\"#333333\">").Append(FormatTick(v)).Append("</text>");
        }

        // 坐标轴边框
        sb.Append("<rect x=\"").Append(F2(left)).Append("\" y=\"").Append(F2(top))
          .Append("\" width=\"").Append(F2(plotWidth)).Append("\" height=\"").Append(F2(plotHeight))
          .Append("\" fill=\"none\" stroke=\"#333333\" stroke-width=\"1\"/>");

        // 轴标题
        sb.Append("<text x=\"").Append(F2(left + plotWidth / 2)).Append("\" y=\"").Append(F2(bottom + 42))
          .Append("\" text-anchor=\"middle\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"12.5\" fill=\"#000000\">位置（mm）</text>");
        sb.Append("<text x=\"18\" y=\"").Append(F2(top + plotHeight / 2))
          .Append("\" text-anchor=\"middle\" font-family=\"").Append(EscapeSvg(fontFamily))
          .Append("\" font-size=\"12.5\" fill=\"#000000\" transform=\"rotate(-90 18 ")
          .Append(F2(top + plotHeight / 2)).Append(")\">移动阻力（N）</text>");

        // 数据系列
        for (var i = 0; i < series.Count; i++)
        {
            var s = series[i];
            if (s.Points.Count == 1)
            {
                var p = s.Points[0];
                AppendMarker(sb, i, MapX(p.X), MapY(p.Y), s.Color);
            }
            else
            {
                sb.Append("<polyline fill=\"none\" stroke=\"").Append(s.Color)
                  .Append("\" stroke-width=\"1.6\" points=\"");
                for (var k = 0; k < s.Points.Count; k++)
                {
                    if (k > 0)
                    {
                        sb.Append(' ');
                    }

                    sb.Append(F2(MapX(s.Points[k].X))).Append(',').Append(F2(MapY(s.Points[k].Y)));
                }

                sb.Append("\"/>");
                foreach (var p in s.Points)
                {
                    AppendMarker(sb, i, MapX(p.X), MapY(p.Y), s.Color);
                }
            }
        }

        // 图例（位于绘图区右侧；周期较多时自动分成多列，避免超出绘图区）
        var legendX = right + 24f;
        var legendStartY = top + 14f;
        const float legendRowHeight = 19f;
        var legendRows = Math.Max(1, (int)Math.Floor((bottom - legendStartY) / legendRowHeight) + 1);
        var legendColumnWidth = 112f;
        for (var i = 0; i < series.Count; i++)
        {
            var s = series[i];
            var legendCol = i / legendRows;
            var legendRow = i % legendRows;
            var legendY = legendStartY + legendRow * legendRowHeight;
            var x = legendX + legendCol * legendColumnWidth;
            sb.Append("<line x1=\"").Append(F2(x)).Append("\" y1=\"").Append(F2(legendY))
              .Append("\" x2=\"").Append(F2(x + 28)).Append("\" y2=\"").Append(F2(legendY))
              .Append("\" stroke=\"").Append(s.Color).Append("\" stroke-width=\"1.8\"/>");
            AppendMarker(sb, i, x + 14, legendY, s.Color);
            sb.Append("<text x=\"").Append(F2(x + 36)).Append("\" y=\"").Append(F2(legendY + 4))
              .Append("\" font-family=\"").Append(EscapeSvg(fontFamily))
              .Append("\" font-size=\"11.5\" fill=\"#000000\">周期").Append(s.CycleNumber).Append("移动阻力</text>");
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static void AppendMarker(System.Text.StringBuilder sb, int seriesIndex, double x, double y, string color)
    {
        const float r = 3.5f;
        var shape = seriesIndex % 6;
        switch (shape)
        {
            case 0: // 方块
                sb.Append("<rect x=\"").Append(F2(x - r)).Append("\" y=\"").Append(F2(y - r))
                  .Append("\" width=\"").Append(F2(r * 2)).Append("\" height=\"").Append(F2(r * 2))
                  .Append("\" fill=\"").Append(color).Append("\"/>");
                break;
            case 1: // 菱形
                sb.Append("<polygon points=\"")
                  .Append(F2(x)).Append(',').Append(F2(y - r * 1.3)).Append(' ')
                  .Append(F2(x + r * 1.3)).Append(',').Append(F2(y)).Append(' ')
                  .Append(F2(x)).Append(',').Append(F2(y + r * 1.3)).Append(' ')
                  .Append(F2(x - r * 1.3)).Append(',').Append(F2(y))
                  .Append("\" fill=\"").Append(color).Append("\"/>");
                break;
            case 2: // 三角形
                sb.Append("<polygon points=\"")
                  .Append(F2(x)).Append(',').Append(F2(y - r * 1.4)).Append(' ')
                  .Append(F2(x + r * 1.2)).Append(',').Append(F2(y + r)).Append(' ')
                  .Append(F2(x - r * 1.2)).Append(',').Append(F2(y + r))
                  .Append("\" fill=\"").Append(color).Append("\"/>");
                break;
            case 3: // 叉号
                sb.Append("<path d=\"M").Append(F2(x - r)).Append(' ').Append(F2(y - r))
                  .Append(" L").Append(F2(x + r)).Append(' ').Append(F2(y + r))
                  .Append(" M").Append(F2(x + r)).Append(' ').Append(F2(y - r))
                  .Append(" L").Append(F2(x - r)).Append(' ').Append(F2(y + r))
                  .Append("\" stroke=\"").Append(color).Append("\" stroke-width=\"1.6\" fill=\"none\"/>");
                break;
            case 4: // 星形
                {
                    var pts = new System.Text.StringBuilder();
                    for (var k = 0; k < 10; k++)
                    {
                        var radius = k % 2 == 0 ? r * 1.5 : r * 0.65;
                        var angle = -Math.PI / 2 + k * Math.PI / 5;
                        if (k > 0)
                        {
                            pts.Append(' ');
                        }

                        pts.Append(F2(x + radius * Math.Cos(angle))).Append(',')
                           .Append(F2(y + radius * Math.Sin(angle)));
                    }

                    sb.Append("<polygon points=\"").Append(pts).Append("\" fill=\"").Append(color).Append("\"/>");
                    break;
                }
            default: // 圆点
                sb.Append("<circle cx=\"").Append(F2(x)).Append("\" cy=\"").Append(F2(y))
                  .Append("\" r=\"").Append(F2(r)).Append("\" fill=\"").Append(color).Append("\"/>");
                break;
        }
    }

    /// <summary>把数值范围扩展为“整齐”的刻度范围，返回（最小值、最大值、步长）。</summary>
    private static (double Min, double Max, double Step) NiceAxis(double min, double max, int targetTicks)
    {
        var rawRange = max - min;
        if (rawRange <= 0)
        {
            rawRange = 1;
        }

        var roughStep = rawRange / Math.Max(1, targetTicks);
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
        var niceMin = Math.Floor(min / step) * step;
        var niceMax = Math.Ceiling(max / step) * step;
        if (niceMax <= niceMin)
        {
            niceMax = niceMin + step;
        }

        return (niceMin, niceMax, step);
    }

    private static string F2(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatTick(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9
            ? Math.Round(value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string EscapeSvg(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static void ComposeEnergyAndWeighing(
        ColumnDescriptor col,
        TestSessionSummary session,
        DataExportService.EnergySummary energy,
        string[] weighingTexts,
        DustCleaningResult calculation,
        (string SectionTitle, string Step1Title, string Step2Title, string Step3Title, string AbilityTitle) titles)
    {
        SectionTitle(col, "能耗：");
        TableGrid(col, headers: new[] { "吸灰总时间（s）", "平均功率（W）", "平均单位能耗（Wh/m²）" }, rows: new[]
        {
            new[]
            {
                energy.TotalDurationSeconds.ToString("F1", CultureInfo.InvariantCulture),
                energy.OverallAveragePower.ToString("F2", CultureInfo.InvariantCulture),
                energy.UnitEnergyConsumption.ToString("F2", CultureInfo.InvariantCulture)
            }
        });

        SectionTitle(col, titles.SectionTitle);
        TableGrid(
            col,
            headers: new[]
            {
                "地刷宽度（mm）",
                titles.Step1Title,
                titles.Step2Title,
                titles.Step3Title,
                "有效灰尘重量（g）",
                titles.AbilityTitle
            },
            rows: new[]
            {
                new[]
                {
                    session.BrushWidthMillimeters.ToString("F2", CultureInfo.InvariantCulture),
                    weighingTexts[0],
                    weighingTexts[1],
                    weighingTexts[2],
                    calculation.EffectiveDustWeight.ToString("F2", CultureInfo.InvariantCulture),
                    calculation.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture)
                }
            });
    }

    private static void ComposeRawDetails(
        ColumnDescriptor col,
        IReadOnlyList<MeasurementSample> validSamples,
        int totalSampleCount,
        int positionDecimalPlaces)
    {
        var totalText = totalSampleCount > validSamples.Count
            ? $"，总采样 {totalSampleCount} 条"
            : string.Empty;
        SectionTitle(col, $"原始数据明细（有效采样点，共 {validSamples.Count} 条{totalText}）：");
        if (validSamples.Count == 0)
        {
            col.Item().Text("无有效采样点。").FontColor(Colors.Grey.Darken1);
            return;
        }

        if (totalSampleCount > validSamples.Count)
        {
            col.Item().PaddingBottom(3).Text(
                    $"注：已过滤 {totalSampleCount - validSamples.Count} 条距离不大于 0 的无效采样点；周期列为 PLC 采集次数寄存器读到的值。")
                .FontSize(7.5f)
                .FontColor(Colors.Grey.Darken1);
        }

        var headers = GetRawDetailHeaders();

        col.Item().Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                foreach (var weight in RawDetailColumnWeights)
                {
                    columns.RelativeColumn(weight);
                }
            });

            table.Header(header =>
            {
                foreach (var title in headers)
                {
                    header.Cell().Element(HeaderCell).Text(title).Bold().FontSize(7.5f);
                }
            });

            foreach (var s in validSamples)
            {
                BodyCell(table, s.CycleNumber.ToString(CultureInfo.InvariantCulture));
                BodyCell(table, s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                BodyCell(table, s.CycleElapsedMs.ToString("F1", CultureInfo.InvariantCulture));
                BodyCell(table, PositionValueFormat.Format(s.Distance, positionDecimalPlaces));
                BodyCell(table, PositionValueFormat.Format(s.StartPosition, positionDecimalPlaces));
                BodyCell(table, PositionValueFormat.Format(s.EndPosition, positionDecimalPlaces));
                BodyCell(table, Math.Round(s.Pressure, 4).ToString(CultureInfo.InvariantCulture));
                BodyCell(table, Math.Round(s.Voltage, 4).ToString(CultureInfo.InvariantCulture));
                BodyCell(table, Math.Round(s.Current, 4).ToString(CultureInfo.InvariantCulture));
                BodyCell(table, Math.Round(s.Power, 4).ToString(CultureInfo.InvariantCulture));
            }
        });
    }

    private static void SectionTitle(ColumnDescriptor col, string title)
    {
        col.Item().PaddingTop(4).PaddingBottom(3).Text(title).Bold().FontSize(9.5f);
    }

    private static void InfoCell(TableDescriptor table, string label, string value)
    {
        table.Cell().PaddingVertical(1.5f).Row(row =>
        {
            row.ConstantItem(70).Text(label).FontColor(Colors.Grey.Darken2);
            row.RelativeItem().Text(value);
        });
    }

    private static void TableGrid(ColumnDescriptor col, string[] headers, IReadOnlyList<string[]> rows)
    {
        col.Item().PaddingBottom(6).Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                foreach (var _ in headers)
                {
                    columns.RelativeColumn();
                }
            });

            table.Header(header =>
            {
                foreach (var title in headers)
                {
                    header.Cell().Element(HeaderCell).Text(title).Bold().FontSize(8.5f);
                }
            });

            foreach (var row in rows)
            {
                foreach (var value in row)
                {
                    BodyCell(table, value);
                }
            }
        });
    }

    private static IContainer HeaderCell(IContainer container) =>
        container
            .Border(0.5f).BorderColor(Colors.Grey.Medium)
            .Background(Colors.Grey.Lighten3)
            .PaddingHorizontal(4).PaddingVertical(2.5f);

    private static void BodyCell(TableDescriptor table, string value)
    {
        table.Cell()
            .Border(0.5f).BorderColor(Colors.Grey.Medium)
            .PaddingHorizontal(4).PaddingVertical(2f)
            .Text(value);
    }

    private static string GetTestModeDisplayName(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    /// <summary>
    /// 选择已安装的中文字体（按优先级：微软雅黑、黑体、宋体、等线）；
    /// 字体目录不可读时退回 QuestPDF 默认字体。
    /// </summary>
    private static string ResolveFontFamily()
    {
        (string FileName, string Family)[] candidates =
        {
            ("msyh", "Microsoft YaHei"),
            ("simhei", "SimHei"),
            ("simsun", "SimSun"),
            ("deng", "DengXian")
        };

        try
        {
            var fontsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrWhiteSpace(fontsDirectory) && Directory.Exists(fontsDirectory))
            {
                var installed = Directory.EnumerateFiles(fontsDirectory)
                    .Select(Path.GetFileNameWithoutExtension)
                    .OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (fileName, family) in candidates)
                {
                    if (installed.Contains(fileName))
                    {
                        return family;
                    }
                }
            }
        }
        catch
        {
            // 字体探测失败时使用 QuestPDF 默认的 Lato 字体
        }

        return "Lato";
    }
}
