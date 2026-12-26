using System.IO;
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

public class HistoryWindowSmokeTests
{
    [Fact]
    public async Task HistoryWindow_CanBeCreatedShownAndRefreshed_WithRealAppResources()
    {
        var dbPath = Path.Combine(
            Path.GetTempPath(),
            $"dust_history_window_smoke_{Guid.NewGuid():N}.db");
        var repo = new TestDataRepository(new SmokeDbContextFactory(dbPath));
        await repo.EnsureInitializedAsync();

        WpfUiTestHost.Run(() =>
        {
            var acquisition = new DataAcquisitionService(_ => new SimulatedPlcClient());
            var export = new DataExportService();
            var dialog = new StubDialogService();
            var dispatcher = new WpfDispatcherService();

            var mainViewModel = new MainViewModel(acquisition, repo, export, dialog, dispatcher);
            var historyViewModel = new HistoryViewModel(repo, mainViewModel, dialog, dispatcher);
            var window = new HistoryWindow(historyViewModel);
            try
            {
                window.Show();
                PumpUntil(
                    () => !historyViewModel.IsRefreshing && historyViewModel.TrendPlotModel is not null,
                    TimeSpan.FromSeconds(20));

                Assert.False(historyViewModel.IsRefreshing);
                Assert.NotNull(historyViewModel.TrendPlotModel);
                Assert.Contains("已读取全部历史记录", historyViewModel.StatusMessage);
            }
            finally
            {
                window.Close();
                _ = mainViewModel.DisposeAsync();
            }
        });
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeout;
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(50),
            DispatcherPriority.Background,
            (_, _) =>
            {
                if (condition() || DateTime.UtcNow >= deadline)
                {
                    frame.Continue = false;
                }
            },
            Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private sealed class SmokeDbContextFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;

        public AppDbContext CreateDbContext() => new(_options);
    }

    private sealed class StubDialogService : IDialogService
    {
        public void ShowSettings(object dataContext) { }
        public bool PromptPassword(string title, string message, string expectedPassword) => true;
        public void ShowHistoryData() { }
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => null;
        public string? ShowOpenFileDialog(string title, string filter) => null;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null) => null;
        public void OpenFile(string filePath) { }
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) { }
        public bool Confirm(string title, string message) => true;
    }
}
