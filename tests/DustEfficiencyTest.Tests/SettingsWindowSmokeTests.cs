using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Wpf;
using DustEfficiencyTest.Wpf.ViewModels;
using DustEfficiencyTest.Wpf.Views;

namespace DustEfficiencyTest.Tests;

public sealed class SettingsWindowSmokeTests
{
    [Fact]
    public void SettingsWindow_LoadsThemeAndAllFourTabViews()
    {
        WpfUiTestHost.Run(() =>
        {
            var window = new SettingsWindow();
            try
            {
                var communicationView = Assert.IsType<CommunicationSettingsView>(
                    window.FindName("CommunicationView"));
                var plcAddressView = Assert.IsType<PlcAddressSettingsView>(
                    window.FindName("PlcAddressView"));
                var scaleReportView = Assert.IsType<ScaleReportSettingsView>(
                    window.FindName("ScaleReportView"));
                var reportInfoView = Assert.IsType<ReportInfoSettingsView>(
                    window.FindName("ReportInfoView"));

                // 各页签的视图通过 TargetKey / 通道键字典定位错误控件
                Assert.NotNull(communicationView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.Communication, nameof(MainViewModel.IpAddress))));
                Assert.Null(communicationView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.Communication, "Unknown")));

                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.Distance, null)));
                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.EndPosition, null)));
                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.ForceDirection, null)));
                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.AshSpreadCount, null)));
                Assert.NotNull(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, PlcReadbackChannelKeys.AshPressCount, null)));
                Assert.Null(plcAddressView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.PlcAddress, "Unknown", null)));

                Assert.NotNull(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, nameof(MainViewModel.ScaleBaudRate))));
                Assert.NotNull(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, nameof(MainViewModel.CreviceLengthMeters))));
                Assert.Null(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, nameof(MainViewModel.ReportTemplateFileName))));
                Assert.Null(scaleReportView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ScaleAndReport, "Unknown")));

                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportCompanyNameChinese))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportCompanyNameEnglish))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportProductNumber))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportProductName))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportOperator))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportTestNumberChinese))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportTestNumberEnglish))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportDepartmentChinese))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportDepartmentEnglish))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportOutputDirectory))));
                Assert.NotNull(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, nameof(MainViewModel.ReportTemplateFileName))));
                Assert.Null(reportInfoView.ResolveErrorTarget(new SettingsValidationErrorInfo(
                    "msg", SettingsErrorSection.ReportInfo, "Unknown")));
            }
            finally
            {
                window.Close();
            }
        });
    }
}
