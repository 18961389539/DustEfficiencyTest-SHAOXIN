using System.Windows;
using System.Windows.Controls;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Wpf.Views;

public partial class CommunicationSettingsView : UserControl
{
    private readonly Dictionary<string, FrameworkElement> _errorTargets;

    public CommunicationSettingsView()
    {
        InitializeComponent();
        _errorTargets = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            [nameof(MainViewModel.IpAddress)] = IpAddressTextBox,
            [nameof(MainViewModel.Port)] = PortNumericUpDown,
            [nameof(MainViewModel.SlaveId)] = SlaveIdNumericUpDown,
            [nameof(MainViewModel.SampleIntervalMs)] = SampleIntervalNumericUpDown
        };
    }

    public FrameworkElement? ResolveErrorTarget(SettingsValidationErrorInfo error) =>
        _errorTargets.TryGetValue(error.TargetKey, out var target) ? target : null;
}
