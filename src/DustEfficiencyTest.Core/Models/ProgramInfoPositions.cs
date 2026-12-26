namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 报表「程序信息」中撒灰、压灰的起止位置（工程值，单位 mm）。
/// 由 PLC 整数寄存器按各自的位置小数位（10^n）缩放得到；次数与吸灰一致。
/// </summary>
public sealed record ProgramInfoPositions(
    double AshSpreadStart,
    double AshSpreadEnd,
    double AshPressStart,
    double AshPressEnd)
{
    public static ProgramInfoPositions Empty { get; } = new(0d, 0d, 0d, 0d);

    public double AshSpreadLength => Math.Max(0d, AshSpreadEnd - AshSpreadStart);
    public double AshPressLength => Math.Max(0d, AshPressEnd - AshPressStart);
}
