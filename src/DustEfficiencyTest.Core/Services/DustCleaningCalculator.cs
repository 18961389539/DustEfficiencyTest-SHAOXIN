using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public readonly record struct DustCleaningResult(
    float InitialDustWeight,
    float FinalDustWeight,
    float EffectiveDustWeight,
    float DustAbilityPercent,
    bool HasInvalidWeightOrder = false,
    string? ValidationWarning = null);

public static class DustCleaningCalculator
{
    public const double MinFloorCreviceLinearDensityGramsPerMm = 0.0290d;
    public const double MaxFloorCreviceLinearDensityGramsPerMm = 0.0340d;

    public static float CalculateRecommendedDustWeight(float brushWidthMillimeters) =>
        CalculateRecommendedDustWeight(TestMode.Carpet, brushWidthMillimeters);

    public static float CalculateRecommendedDustWeight(
        TestMode mode,
        float brushWidthMillimeters,
        float creviceLengthMeters = 1f)
    {
        var brushWidthMeters = brushWidthMillimeters / 1000f;
        if (brushWidthMeters <= 0f)
        {
            return 0f;
        }

        return mode switch
        {
            // GB/T 38048.2-2021 / IEC 62885-2 5.1.4: B × 0.7 m × 50 g/m²（1 型试验灰尘）
            TestMode.HardFloor => (float)Math.Round(
                Math.Max(0f, brushWidthMeters * 0.7f * 50f),
                2),
            // GB/T 38048.2-2021 5.2.2: 0.0290~0.0340 g/mm 线密度，取中值 0.0315 g/mm
            TestMode.FloorCrevice => creviceLengthMeters > 0f
                ? (float)Math.Round(creviceLengthMeters * 1000f * 0.0315f, 2)
                : 0f,
            // GB/T 38048.2-2021 5.3.4: B × 0.7 m × (125±0.1) g/m²（2 型试验灰尘）
            _ => (float)Math.Round(
                Math.Max(0f, brushWidthMeters * 0.7f * 125f),
                2)
        };
    }

    public static (float MinGrams, float MaxGrams) GetFloorCreviceDustRange(float creviceLengthMeters)
    {
        if (creviceLengthMeters <= 0f)
        {
            return (0f, 0f);
        }

        var lengthMm = creviceLengthMeters * 1000f;
        return (
            (float)Math.Round(lengthMm * MinFloorCreviceLinearDensityGramsPerMm, 2),
            (float)Math.Round(lengthMm * MaxFloorCreviceLinearDensityGramsPerMm, 2));
    }

    public static (double LinearDensityGramsPerMm, bool IsWithinStandardRange) EvaluateFloorCreviceDustDensity(
        float initialDustGrams,
        float creviceLengthMeters)
    {
        if (initialDustGrams <= 0f || creviceLengthMeters <= 0f)
        {
            return (0d, false);
        }

        var density = Math.Round(initialDustGrams / (creviceLengthMeters * 1000d), 4);
        var valid = density >= MinFloorCreviceLinearDensityGramsPerMm &&
                    density <= MaxFloorCreviceLinearDensityGramsPerMm;
        return (density, valid);
    }

    public static DustCleaningResult Calculate(
        TestMode mode,
        float step1Weight,
        float step2Weight,
        float step3Weight,
        float brushWidthMillimeters,
        float creviceLengthMeters)
    {
        float initialDust;
        float finalDust;
        float effectiveDust;
        float abilityPercent;
        var hasInvalidOrder = false;
        string? warning = null;

        if (mode == TestMode.FloorCrevice)
        {
            var rawInitial = step2Weight - step1Weight;
            var rawFinal = step3Weight - step1Weight;
            if (step1Weight > 0f && step2Weight > 0f && rawInitial <= 0f)
            {
                hasInvalidOrder = true;
                warning = "板条和灰总重应大于板条净重。";
            }
            else if (step1Weight > 0f && step3Weight > 0f && rawFinal < 0f)
            {
                hasInvalidOrder = true;
                warning = "吸灰后板条重量不应小于板条净重。";
            }
            else if (step2Weight > 0f && step3Weight > 0f && step3Weight > step2Weight)
            {
                hasInvalidOrder = true;
                warning = "吸灰后板条重量不应高于吸灰前总重。";
            }

            initialDust = Math.Max(0f, rawInitial);
            finalDust = Math.Max(0f, rawFinal);
            effectiveDust = Math.Max(0f, initialDust - finalDust);
            var brushWidthMeters = brushWidthMillimeters / 1000f;

            abilityPercent = initialDust > 0f && brushWidthMeters > 0f
                ? (float)Math.Round(
                    (effectiveDust / initialDust) *
                    (creviceLengthMeters / brushWidthMeters) *
                    Math.Cos(Math.PI / 4.0) *
                    100.0,
                    2)
                : 0f;
        }
        else if (mode == TestMode.HardFloor)
        {
            var rawFinal = step3Weight - step2Weight;
            if (step2Weight > 0f && step3Weight > 0f && rawFinal < 0f)
            {
                hasInvalidOrder = true;
                warning = "擦拭后干布重不应小于干布净重。";
            }
            else if (step1Weight > 0f && rawFinal > step1Weight)
            {
                hasInvalidOrder = true;
                warning = "擦拭残留灰尘量不应超过撒布灰尘总重。";
            }

            initialDust = Math.Max(0f, step1Weight);
            finalDust = Math.Max(0f, rawFinal);
            effectiveDust = Math.Max(0f, initialDust - finalDust);
            abilityPercent = initialDust > 0f
                ? (float)Math.Round(effectiveDust / initialDust * 100f, 2)
                : 0f;
        }
        else
        {
            var rawEffective = step3Weight - step2Weight;
            if (step2Weight > 0f && step3Weight > 0f && rawEffective < 0f)
            {
                hasInvalidOrder = true;
                warning = "吸灰后尘桶重量不应小于尘桶净重。";
            }
            else if (step1Weight > 0f && rawEffective > step1Weight)
            {
                hasInvalidOrder = true;
                warning = "尘桶增重超过施加灰尘重量，请核对称重或考虑地毯纤维脱落。";
            }

            initialDust = Math.Max(0f, step1Weight);
            effectiveDust = Math.Max(0f, rawEffective);
            finalDust = Math.Max(0f, initialDust - effectiveDust);
            abilityPercent = initialDust > 0f
                ? (float)Math.Round(effectiveDust / initialDust * 100f, 2)
                : 0f;
        }

        return new DustCleaningResult(
            (float)Math.Round(initialDust, 2),
            (float)Math.Round(finalDust, 2),
            (float)Math.Round(effectiveDust, 2),
            abilityPercent,
            hasInvalidOrder,
            warning);
    }
}
