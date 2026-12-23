using System.Runtime.ExceptionServices;
using System.Windows;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Wpf;
using DustEfficiencyTest.Wpf.ViewModels;
using DustEfficiencyTest.Wpf.Views;

namespace DustEfficiencyTest.Tests;

public sealed class SettingsWindowSmokeTests
{
    [Fact]
    public void SettingsWindow_LoadsThemeAndAllThreeTabViews()
    {
        RunOnStaThread(() =>
        {
            var app = new App();
            app.InitializeComponent();

            var window = new SettingsWindow();
            try
            {
                var communicationView = Assert.IsType<CommunicationSettingsView>(
                    window.FindName("CommunicationView"));
                var plcAddressView = Assert.IsType<PlcAddressSettingsView>(
                    window.FindName("PlcAddressView"));
                var scaleReportView = Assert.IsType<ScaleReportSettingsView>(
                    window.FindName("ScaleReportView"));

                // 各页签的视图通过 TargetKey / 通道键字典定位错误控件
                Assert.NotNull(communicationView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.Communication, nameof(MainViewModel.IpAddress))));
                Assert.Null(communicationView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.Communication, "Unknown")));

                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.Distance, null)));
                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.EndPosition, null)));
                Assert.Null(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, "Unknown", null)));

                Assert.NotNull(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, nameof(MainViewModel.ScaleBaudRate))));
                Assert.NotNull(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, nameof(MainViewModel.ReportTemplateFileName))));
                Assert.Null(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, "Unknown")));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "界面冒烟测试在 STA 线程上超时。");
        captured?.Throw();
    }
}
