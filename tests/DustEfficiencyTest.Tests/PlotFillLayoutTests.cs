using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Tests;

public class PlotFillLayoutTests
{
    [Fact]
    public async Task MainWindow_PlotFillToggle_ExpandsPressureAndPowerPanelsThenRestores()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dust_fill_layout_{Guid.NewGuid():N}.db");
        var repo = new TestDataRepository(new DiagDbContextFactory(dbPath));
        await repo.EnsureInitializedAsync();

        WpfUiTestHost.Run(() =>
        {
            var acquisition = new DataAcquisitionService(_ => new SimulatedPlcClient());
            var viewModel = new MainViewModel(
                acquisition, repo, new DataExportService(), new StubDialogService(), new WpfDispatcherService());
            var window = new MainWindow { DataContext = viewModel };
            try
            {
                window.Show();
                Pump(TimeSpan.FromMilliseconds(600));

                var plots = Descendants(window).OfType<OxyPlot.Wpf.PlotView>().ToList();
                Assert.True(plots.Count >= 2);
                var borders = plots
                    .Select(plot => (Border)VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(plot)))
                    .ToList();
                var pressureBorder = borders[0];
                var powerBorder = borders[1];
                var initialTotal = pressureBorder.ActualHeight + powerBorder.ActualHeight;
                Assert.True(initialTotal > 200);

                viewModel.TogglePlotFillCommand.Execute(MainViewModel.PressurePlotKey);
                Pump(TimeSpan.FromMilliseconds(300));
                Assert.True(pressureBorder.ActualHeight >= initialTotal * 0.9,
                    $"压力面板未填满: {pressureBorder.ActualHeight:F0}/{initialTotal:F0}");

                // 直接从压力切到功率：下方面板必须回到第 0 行并跨两行才能填满，原先只跨第 1 行只有半高
                viewModel.TogglePlotFillCommand.Execute(MainViewModel.PowerPlotKey);
                Pump(TimeSpan.FromMilliseconds(300));
                Assert.True(powerBorder.ActualHeight >= initialTotal * 0.9,
                    $"功率面板未填满: {powerBorder.ActualHeight:F0}/{initialTotal:F0}");
                Assert.True(plots[1].ActualHeight >= initialTotal * 0.85,
                    $"功率曲线未随面板拉伸: {plots[1].ActualHeight:F0}/{initialTotal:F0}");

                viewModel.TogglePlotFillCommand.Execute(MainViewModel.PowerPlotKey);
                Pump(TimeSpan.FromMilliseconds(300));
                Assert.InRange(pressureBorder.ActualHeight, initialTotal * 0.4, initialTotal * 0.6);
                Assert.InRange(powerBorder.ActualHeight, initialTotal * 0.4, initialTotal * 0.6);
            }
            finally
            {
                window.Close();
                _ = viewModel.DisposeAsync();
            }
        });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child))
            {
                yield return nested;
            }
        }
    }

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(50),
            DispatcherPriority.Background,
            (_, _) => frame.Continue = false,
            Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private sealed class DiagDbContextFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;

        public AppDbContext CreateDbContext() => new(_options);
    }

    private sealed class StubDialogService : IDialogService
    {
        public void ShowSettings(object dataContext) { }
        public bool PromptPassword(string title, string message, string expectedPassword) => false;
        public void ShowHistoryData() { }
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => null;
        public string? ShowOpenFileDialog(string title, string filter) => null;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null) => null;
        public void OpenFile(string filePath) { }
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) { }
        public bool Confirm(string title, string message) => false;
    }
}
