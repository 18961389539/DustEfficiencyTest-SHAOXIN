using System.Windows;
using System.Windows.Controls;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Wpf.Views;

public partial class ReportInfoSettingsView : UserControl
{
    private readonly Dictionary<string, FrameworkElement> _errorTargets;

    public ReportInfoSettingsView()
    {
        InitializeComponent();
        _errorTargets = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            [nameof(MainViewModel.ReportCompanyNameChinese)] = ReportCompanyNameChineseTextBox,
            [nameof(MainViewModel.ReportCompanyNameEnglish)] = ReportCompanyNameEnglishTextBox,
            [nameof(MainViewModel.ReportProductNumber)] = ReportProductNumberTextBox,
            [nameof(MainViewModel.ReportProductName)] = ReportProductNameTextBox,
            [nameof(MainViewModel.ReportOperator)] = ReportOperatorTextBox,
            [nameof(MainViewModel.ReportTestNumberChinese)] = ReportTestNumberChineseTextBox,
            [nameof(MainViewModel.ReportTestNumberEnglish)] = ReportTestNumberEnglishTextBox,
            [nameof(MainViewModel.ReportDepartmentChinese)] = ReportDepartmentChineseTextBox,
            [nameof(MainViewModel.ReportDepartmentEnglish)] = ReportDepartmentEnglishTextBox,
            [nameof(MainViewModel.ReportOutputDirectory)] = ReportOutputDirectoryTextBox,
            [nameof(MainViewModel.ReportTemplateFileName)] = ReportTemplateFileNameTextBox
        };
    }

    public FrameworkElement? ResolveErrorTarget(SettingsValidationErrorInfo error) =>
        _errorTargets.TryGetValue(error.TargetKey, out var target) ? target : null;
}
