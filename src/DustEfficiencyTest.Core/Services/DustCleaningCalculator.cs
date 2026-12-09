using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Core.Services;

public readonly record struct DustCleaningResult(
    float InitialDustWeight,
    float FinalDustWeight,
    float EffectiveDustWeight,
    float DustAbilityPercent);

public static class DustCleaningCalculator
{
    public static float CalculateRecommendedDustWeight(float brushWidthMillimeters)
    {
        var brushWidthMeters = brushWidthMillimeters / 1000f;
        if (brushWidthMeters <= 0f)
        {
            return 0f;
        }

        return (float)Math.Round(
            Math.Max(0f, (brushWidthMeters - 0.02f) * 0.7f * 125f),
            2);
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

        if (mode == TestMode.FloorCrevice)
        {
            initialDust = Math.Max(0f, step2Weight - step1Weight);
            finalDust = Math.Max(0f, step3Weight - step1Weight);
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
        else
        {
            initialDust = Math.Max(0f, step1Weight);
            effectiveDust = Math.Max(0f, step3Weight - step2Weight);
            finalDust = Math.Max(0f, initialDust - effectiveDust);
            abilityPercent = initialDust > 0f
                ? (float)Math.Round(effectiveDust / initialDust * 100f, 2)
                : 0f;
        }

        return new DustCleaningResult(
            (float)Math.Round(initialDust, 2),
            (float)Math.Round(finalDust, 2),
            (float)Math.Round(effectiveDust, 2),
            abilityPercent);
    }
}
