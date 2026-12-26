namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 施力方向（PLC 方向寄存器值：1=推力，2=拉力）。
/// 用于采集曲线时区分推力曲线与拉力曲线。
/// </summary>
public enum ForceDirection
{
    Unknown = 0,
    Push = 1,
    Pull = 2
}

public static class ForceDirectionExtensions
{
    public const int PushPlcValue = 1;
    public const int PullPlcValue = 2;

    /// <summary>把 PLC 方向寄存器的原始值映射为施力方向；仅 1/2 有效，其余视为未知。</summary>
    public static ForceDirection FromPlcValue(double value)
    {
        if (!double.IsFinite(value))
        {
            return ForceDirection.Unknown;
        }

        return (int)Math.Round(value) switch
        {
            PushPlcValue => ForceDirection.Push,
            PullPlcValue => ForceDirection.Pull,
            _ => ForceDirection.Unknown
        };
    }

    public static string ToDisplayText(this ForceDirection direction) => direction switch
    {
        ForceDirection.Push => "推力",
        ForceDirection.Pull => "拉力",
        _ => "未知"
    };
}
