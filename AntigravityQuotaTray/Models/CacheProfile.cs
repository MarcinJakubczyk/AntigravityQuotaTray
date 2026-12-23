namespace AntigravityQuotaTray.Models;

internal sealed record CacheProfile(TimeSpan HotEnd, TimeSpan WarmEnd, TimeSpan CoolingEnd,
    int Samples, bool HotMeasured, bool WarmMeasured, bool CoolingMeasured)
{
    internal static readonly CacheProfile Default = new(TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(5.5), 0, false, false, false);

    internal bool Measured(CacheWarmthState state) => state switch
    {
        CacheWarmthState.Hot => HotMeasured,
        CacheWarmthState.Warm => WarmMeasured,
        _ => CoolingMeasured
    };

    internal double Fraction(CacheWarmthState state, TimeSpan? remaining)
    {
        var duration = state switch
        {
            CacheWarmthState.Hot => HotEnd,
            CacheWarmthState.Warm => WarmEnd - HotEnd,
            CacheWarmthState.Cooling => CoolingEnd - WarmEnd,
            _ => TimeSpan.Zero
        };
        return duration > TimeSpan.Zero ? Math.Clamp(remaining.GetValueOrDefault() / duration, 0, 1) : 0;
    }
}
