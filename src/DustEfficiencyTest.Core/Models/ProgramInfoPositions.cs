namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 报表「程序信息」中撒灰、压灰的起止位置（工程值，单位 mm）与各自次数。
/// 起止位置由 PLC 整数寄存器按各自的位置小数位（10^n）缩放得到；
/// 撒灰次数、压灰次数分别读取各自的次数地址，吸灰次数沿用采集次数地址。
/// </summary>
public sealed record ProgramInfoPositions(
    double AshSpreadStart,
    double AshSpreadEnd,
    double AshPressStart,
    double AshPressEnd,
    int AshSpreadCount = 0,
    int AshPressCount = 0)
{
    public static ProgramInfoPositions Empty { get; } = new(0d, 0d, 0d, 0d);

    public double AshSpreadLength => Math.Max(0d, AshSpreadEnd - AshSpreadStart);
    public double AshPressLength => Math.Max(0d, AshPressEnd - AshPressStart);
}
