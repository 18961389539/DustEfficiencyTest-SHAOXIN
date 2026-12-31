using System.IO;
using DustEfficiencyTest.Core.Modbus;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using DustEfficiencyTest.Wpf.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace DustEfficiencyTest.Tests;

public class HistoryPagePersistenceTests
{
    [Fact]
    public void HistoryViewStateService_SavesLoadsAndToleratesCorruptFile()
    {
        var root = CreateTempRoot();
        try
        {
            var layout = new LocalDataLayout(root);
            var service = new HistoryViewStateService(layout);
            Assert.Equal(HistoryViewState.Default, service.Load());

            var state = new HistoryViewState
            {
                SearchText = "批次A",
                PlcSearchText = "192.168.1.10",
                SelectedDateFilter = "最近 7 天",
                SelectedModeFilter = "硬地板模式",
                SelectedSortOrder = "除尘能力高→低",
                CustomStartDate = new DateTime(2026, 12, 20),
                CustomEndDate = new DateTime(2026, 12, 25),
                MinDustAbilityText = "95",
                MaxDustAbilityText = "100",
                OnlyWithSamples = true,
                OnlyOutliers = true,
                OnlyInRangeSamples = true,
                SamplePageSize = 200,
                SelectedSampleMetric = "功率"
            };
            service.Save(state);
            Assert.Equal(state, service.Load());

            File.WriteAllText(service.StateFilePath, "{ not valid json");
            Assert.Equal(HistoryViewState.Default, service.Load());
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task HistoryViewModel_RestoresFiltersSortAndSamplePreferencesAcrossInstances()
    {
        var root = CreateTempRoot();
        try
        {
            await using var ctx = await CreateContextAsync(root);
            var statePath = ((IDataDirectoryProvider)ctx.Repo).DataLayout.HistoryViewStatePath;

            using (var vm = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                vm.SearchText = "试验";
                vm.PlcSearchText = "192.168.1.10";
                vm.SelectedDateFilter = "最近 7 天";
                vm.SelectedModeFilter = "硬地板模式";
                vm.SelectedSortOrder = "除尘能力高→低";
                vm.CustomStartDate = new DateTime(2026, 12, 20);
                vm.CustomEndDate = new DateTime(2026, 12, 25);
                vm.MinDustAbilityText = "95";
                vm.MaxDustAbilityText = "100";
                vm.OnlyWithSamples = true;
                vm.OnlyOutliers = true;
                vm.OnlyInRangeSamples = true;
                vm.SamplePageSize = 200;
                vm.SelectedSampleMetric = "功率";
                vm.FlushViewState();
            }

            Assert.True(File.Exists(statePath));

            using (var restored = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                await restored.InitializeAsync();
                Assert.Equal("试验", restored.SearchText);
                Assert.Equal("192.168.1.10", restored.PlcSearchText);
                Assert.Equal("最近 7 天", restored.SelectedDateFilter);
                Assert.Equal("硬地板模式", restored.SelectedModeFilter);
                Assert.Equal("除尘能力高→低", restored.SelectedSortOrder);
                Assert.Equal(new DateTime(2026, 12, 20), restored.CustomStartDate);
                Assert.Equal(new DateTime(2026, 12, 25), restored.CustomEndDate);
                Assert.Equal("95", restored.MinDustAbilityText);
                Assert.Equal("100", restored.MaxDustAbilityText);
                Assert.True(restored.OnlyWithSamples);
                Assert.True(restored.OnlyOutliers);
                Assert.True(restored.OnlyInRangeSamples);
                Assert.Equal(200, restored.SamplePageSize);
                Assert.Equal("功率", restored.SelectedSampleMetric);
                Assert.Contains("已恢复上次保存的筛选与排序条件", restored.StatusMessage);

                // 点击列头排序也应同步持久化
                restored.ApplyColumnSort("DustAbilityPercent");
                Assert.Equal("除尘能力低→高", restored.SelectedSortOrder);
                restored.FlushViewState();
            }

            using (var afterColumnSort = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                Assert.Equal("除尘能力低→高", afterColumnSort.SelectedSortOrder);
                Assert.Equal("试验", afterColumnSort.SearchText);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task HistoryViewModel_ResetFilters_ClearsPersistedPreferences()
    {
        var root = CreateTempRoot();
        try
        {
            await using var ctx = await CreateContextAsync(root);

            using (var vm = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                vm.SearchText = "旧条件";
                vm.SelectedSortOrder = "名称 A→Z";
                vm.OnlyOutliers = true;
                vm.SamplePageSize = 1000;
                vm.FlushViewState();
            }

            using (var restored = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                Assert.Equal("旧条件", restored.SearchText);
                Assert.Equal("名称 A→Z", restored.SelectedSortOrder);
                restored.ResetFiltersCommand.Execute(null);
                restored.FlushViewState();
            }

            using (var afterReset = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher))
            {
                Assert.Equal(string.Empty, afterReset.SearchText);
                Assert.Equal("全部日期", afterReset.SelectedDateFilter);
                Assert.Equal("全部模式", afterReset.SelectedModeFilter);
                Assert.Equal("最新优先", afterReset.SelectedSortOrder);
                Assert.False(afterReset.OnlyOutliers);
                Assert.False(afterReset.OnlyInRangeSamples);
                Assert.Equal(500, afterReset.SamplePageSize);
                Assert.Equal("电子秤 (g)", afterReset.SelectedSampleMetric);
                Assert.Null(afterReset.CustomStartDate);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task HistoryViewModel_RestoreViewState_FallsBackWhenSavedOptionsAreInvalid()
    {
        var root = CreateTempRoot();
        try
        {
            await using var ctx = await CreateContextAsync(root);
            var service = new HistoryViewStateService(((IDataDirectoryProvider)ctx.Repo).DataLayout);
            service.Save(new HistoryViewState
            {
                SearchText = new string('A', 200),
                SelectedDateFilter = "不存在的日期选项",
                SelectedModeFilter = "未知模式",
                SelectedSortOrder = "未知排序",
                SamplePageSize = 999,
                SelectedSampleMetric = "未知指标",
                CustomStartDate = new DateTime(2026, 12, 20)
            });

            using var vm = new HistoryViewModel(ctx.Repo, ctx.Main, ctx.Dialog, ctx.Dispatcher);

            Assert.Equal(120, vm.SearchText.Length);
            Assert.Equal("全部日期", vm.SelectedDateFilter);
            Assert.Equal("全部模式", vm.SelectedModeFilter);
            Assert.Equal("最新优先", vm.SelectedSortOrder);
            Assert.Equal("电子秤 (g)", vm.SelectedSampleMetric);
            Assert.Equal(500, vm.SamplePageSize);
            Assert.Equal(new DateTime(2026, 12, 20), vm.CustomStartDate);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static string CreateTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"dust_history_persist_{Guid.NewGuid():N}");

    private static void DeleteTempRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论
        }
    }

    private static async Task<PersistenceTestContext> CreateContextAsync(string root)
    {
        var dbPath = Path.Combine(root, "Database", LocalDataLayout.DatabaseFileName);
        var repo = new TestDataRepository(new TestDbContextFactory(dbPath));
        await repo.EnsureInitializedAsync();
        var dialog = new FakeDialogService();
        var dispatcher = new InlineDispatcherService();
        var main = new MainViewModel(
            new DataAcquisitionService(_ => new SimulatedPlcClient()), repo, new DataExportService(), dialog, dispatcher);
        await main.InitializeAsync();
        return new PersistenceTestContext(repo, main, dialog, dispatcher);
    }

    private sealed class PersistenceTestContext(
        TestDataRepository repo,
        MainViewModel main,
        FakeDialogService dialog,
        InlineDispatcherService dispatcher) : IAsyncDisposable
    {
        public TestDataRepository Repo { get; } = repo;
        public MainViewModel Main { get; } = main;
        public FakeDialogService Dialog { get; } = dialog;
        public InlineDispatcherService Dispatcher { get; } = dispatcher;

        public async ValueTask DisposeAsync() => await Main.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class InlineDispatcherService : IDispatcherService
    {
        public void Invoke(Action action) => action();
        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public string? SavePathToReturn { get; set; }
        public void ShowSettings(object dataContext) { }
        public bool PromptPassword(string title, string message, string expectedPassword) => true;
        public void ShowHistoryData() { }
        public string? ShowSaveFileDialog(string title, string filter, string defaultFileName) => SavePathToReturn;
        public string? ShowOpenFileDialog(string title, string filter) => null;
        public string? ShowFolderBrowserDialog(string title, string? initialDirectory = null) => null;
        public void OpenFile(string filePath) { }
        public void ShowInfo(string title, string message) { }
        public void ShowError(string title, string message) { }
        public bool Confirm(string title, string message) => true;
    }

    private sealed class TestDbContextFactory(string dbPath) : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;

        public AppDbContext CreateDbContext() => new(_options);
    }
}
