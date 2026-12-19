namespace ToneForge.Audio;

/// <summary>
/// Fixed-memory, allocation-free-after-construction timing histogram. Min, mean and max are exact;
/// percentiles are approximated to within one logarithmic bucket (about 0.55% relative width).
/// </summary>
internal sealed class AudioTimingDistributionAccumulator
{
    private const double FloorMilliseconds = 0.0001;
    private const int BinsPerOctave = 128;
    private const int BucketCount = 4096;
    private static readonly double[] DisplayBounds = [1, 5, 10, 20, 50];
    private readonly long[] _quantileBuckets = new long[BucketCount];
    private readonly long[] _displayBuckets = new long[DisplayBounds.Length + 1];
    private long _count;
    private double _sum;
    private double _min = double.PositiveInfinity;
    private double _max;

    internal void Observe(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        _count++;
        _sum += milliseconds;
        _min = Math.Min(_min, milliseconds);
        _max = Math.Max(_max, milliseconds);
        int bucket = milliseconds <= FloorMilliseconds ? 0 :
            (int)Math.Clamp(1 + Math.Floor(Math.Log2(milliseconds / FloorMilliseconds) * BinsPerOctave),
                1, BucketCount - 1);
        _quantileBuckets[bucket]++;
        int displayBucket = 0;
        while (displayBucket < DisplayBounds.Length && milliseconds >= DisplayBounds[displayBucket])
            displayBucket++;
        _displayBuckets[displayBucket]++;
    }

    internal AudioTimingDistribution Snapshot()
    {
        if (_count == 0) return new AudioTimingDistribution();
        return new AudioTimingDistribution
        {
            Count = _count,
            Min = _min,
            Mean = _sum / _count,
            P50 = Percentile(0.50),
            P95 = Percentile(0.95),
            P99 = Percentile(0.99),
            Max = _max,
            HistogramUpperBoundsMilliseconds = (double[])DisplayBounds.Clone(),
            HistogramCounts = (long[])_displayBuckets.Clone()
        };
    }

    private double Percentile(double percentile)
    {
        long rank = Math.Max(1, (long)Math.Ceiling(_count * percentile));
        long seen = 0;
        for (int index = 0; index < _quantileBuckets.Length; index++)
        {
            seen += _quantileBuckets[index];
            if (seen < rank) continue;
            double estimate = index == 0 ? FloorMilliseconds / 2 :
                FloorMilliseconds * Math.Pow(2, (index - 0.5) / BinsPerOctave);
            return Math.Clamp(estimate, _min, _max);
        }
        return _max;
    }
}
