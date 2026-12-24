using System.Reflection;
using DustEfficiencyTest.Wpf;
using DustEfficiencyTest.Wpf.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DustEfficiencyTest.Tests;

public class AppServiceRegistrationTests
{
    [Fact]
    public void ConfigureServices_RegistersHistoryWindowFactory_ForDialogService()
    {
        var services = new ServiceCollection();
        var configure = typeof(App).GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(configure);
        configure.Invoke(null, [services]);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<WpfDialogService>(provider.GetRequiredService<IDialogService>());
        Assert.NotNull(provider.GetRequiredService<Func<HistoryWindow>>());
    }
}
