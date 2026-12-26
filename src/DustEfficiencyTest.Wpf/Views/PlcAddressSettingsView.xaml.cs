using System.Windows;
using System.Windows.Controls;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Wpf.Views;

public partial class PlcAddressSettingsView : UserControl
{
    private readonly Dictionary<string, FrameworkElement> _errorTargets;

    public PlcAddressSettingsView()
    {
        InitializeComponent();
        _errorTargets = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            [PlcReadbackChannelKeys.Trigger] = TriggerChannelCard,
            [PlcReadbackChannelKeys.CycleCount] = CycleCountChannelCard,
            [PlcReadbackChannelKeys.Distance] = DistanceChannelCard,
            [PlcReadbackChannelKeys.Pressure] = PressureChannelCard,
            [PlcReadbackChannelKeys.Voltage] = VoltageChannelCard,
            [PlcReadbackChannelKeys.Current] = CurrentChannelCard,
            [PlcReadbackChannelKeys.Power] = PowerChannelCard,
            [PlcReadbackChannelKeys.StartPosition] = StartPositionChannelCard,
            [PlcReadbackChannelKeys.EndPosition] = EndPositionChannelCard,
            [PlcReadbackChannelKeys.ForceDirection] = ForceDirectionChannelCard,
            [PlcReadbackChannelKeys.AshSpreadStart] = AshSpreadStartChannelCard,
            [PlcReadbackChannelKeys.AshSpreadEnd] = AshSpreadEndChannelCard,
            [PlcReadbackChannelKeys.AshSpreadCount] = AshSpreadCountChannelCard,
            [PlcReadbackChannelKeys.AshPressStart] = AshPressStartChannelCard,
            [PlcReadbackChannelKeys.AshPressEnd] = AshPressEndChannelCard,
            [PlcReadbackChannelKeys.AshPressCount] = AshPressCountChannelCard
        };
    }

    public FrameworkElement? ResolveErrorTarget(SettingsValidationErrorInfo error) =>
        _errorTargets.TryGetValue(error.TargetKey, out var target) ? target : null;
}
