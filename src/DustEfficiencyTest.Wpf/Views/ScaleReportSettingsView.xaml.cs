using System.Windows;
using System.Windows.Controls;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Wpf.Views;

public partial class ScaleReportSettingsView : UserControl
{
    private readonly Dictionary<string, FrameworkElement> _errorTargets;

    public ScaleReportSettingsView()
    {
        InitializeComponent();
        _errorTargets = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            [nameof(MainViewModel.ScaleBaudRate)] = ScaleBaudRateComboBox,
            [nameof(MainViewModel.ScaleCaptureMilliseconds)] = ScaleCaptureMillisecondsNumericUpDown,
            [nameof(MainViewModel.BrushWidthMillimeters)] = BrushWidthNumericUpDown,
            [nameof(MainViewModel.CreviceLengthMeters)] = CreviceLengthNumericUpDown,
            [nameof(MainViewModel.ReportOutputDirectory)] = ReportOutputDirectoryTextBox,
            [nameof(MainViewModel.ReportTemplateFileName)] = ReportTemplateFileNameTextBox
        };
    }

    public FrameworkElement? ResolveErrorTarget(SettingsValidationErrorInfo error) =>
        _errorTargets.TryGetValue(error.TargetKey, out var target) ? target : null;
}
