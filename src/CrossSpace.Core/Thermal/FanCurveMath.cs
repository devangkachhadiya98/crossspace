namespace CrossSpace.Core.Thermal;

/// <summary>
/// Pure mathematical helpers for piecewise fan-curve duty interpolation
/// and Fan Affinity Law acoustic dBA estimation.
/// </summary>
public static class FanCurveMath
{
    /// <summary>
    /// Linearly interpolates a 0..100 fan duty percentage across sorted temperature/duty knots.
    /// </summary>
    public static int InterpolateDutyPercent(double tempC, int[] tempsC, int[] dutiesPct)
    {
        if (tempsC == null || dutiesPct == null || tempsC.Length == 0 || tempsC.Length != dutiesPct.Length)
        {
            return 50;
        }

        if (tempC <= tempsC[0])
        {
            return Math.Clamp(dutiesPct[0], 0, 100);
        }

        for (int i = 1; i < tempsC.Length; i++)
        {
            if (tempC <= tempsC[i])
            {
                double span = Math.Max(1.0, tempsC[i] - tempsC[i - 1]);
                double ratio = (tempC - tempsC[i - 1]) / span;
                double interpolated = dutiesPct[i - 1] + (ratio * (dutiesPct[i] - dutiesPct[i - 1]));
                return (int)Math.Clamp(Math.Round(interpolated), 0, 100);
            }
        }

        return Math.Clamp(dutiesPct[^1], 0, 100);
    }

    /// <summary>
    /// Estimates near-field acoustic sound pressure (dBA at ~40 cm) using Fan Affinity Laws
    /// (L = L_base + 50 * log10(N / N_base)) with logarithmic summation for dual rotors.
    /// Returns 0 when neither fan reports positive RPM.
    /// </summary>
    public static (double Dba, string Label) EstimateAcousticDba(
        int cpuFanRpm,
        int gpuFanRpm,
        double baselineRpm = 1800.0,
        double baselineDba = 21.0)
    {
        double db1 = cpuFanRpm > 400
            ? baselineDba + 50.0 * Math.Log10(Math.Max(1.0, cpuFanRpm) / baselineRpm)
            : 0.0;
        double db2 = gpuFanRpm > 400
            ? baselineDba + 50.0 * Math.Log10(Math.Max(1.0, gpuFanRpm) / baselineRpm)
            : 0.0;

        double totalDba = 0.0;
        if (db1 > 0 && db2 > 0)
        {
            totalDba = 10.0 * Math.Log10(Math.Pow(10.0, db1 / 10.0) + Math.Pow(10.0, db2 / 10.0));
        }
        else if (db1 > 0 || db2 > 0)
        {
            totalDba = Math.Max(db1, db2);
        }

        if (totalDba <= 0.1)
        {
            return (0.0, "Zero RPM");
        }

        double rounded = Math.Round(Math.Max(19.5, totalDba), 1);
        string label = rounded switch
        {
            < 24.5 => "Whisper Quiet",
            < 31.5 => "Low Audible",
            < 38.5 => "Moderate Airflow",
            < 44.5 => "Audible Cool",
            _ => "Max Acoustic"
        };

        return (rounded, label);
    }
}
