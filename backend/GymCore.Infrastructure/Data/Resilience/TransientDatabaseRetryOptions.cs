namespace GymCore.Infrastructure.Data.Resilience
{
    public sealed record TransientDatabaseRetryOptions(
        int MaxRetryCount = 3,
        TimeSpan? BaseDelay = null,
        double BackoffFactor = 2.5,
        TimeSpan? MaxDelay = null,
        double JitterFactor = 0.2)
    {
        public static TransientDatabaseRetryOptions Default { get; } = new();

        public TimeSpan EffectiveBaseDelay => BaseDelay ?? TimeSpan.FromSeconds(2);

        public TimeSpan EffectiveMaxDelay => MaxDelay ?? TimeSpan.FromSeconds(15);

        public int MaxAttempts => Math.Max(1, MaxRetryCount + 1);

        public TimeSpan CalculateDelay(int retryAttempt, Func<double>? nextRandom = null)
        {
            if (retryAttempt <= 0)
            {
                return TimeSpan.Zero;
            }

            var baseMs = Math.Max(0.0, EffectiveBaseDelay.TotalMilliseconds);
            var maxMs = Math.Max(0.0, EffectiveMaxDelay.TotalMilliseconds);
            var factor = Math.Max(1.0, BackoffFactor);
            var jitter = Math.Clamp(JitterFactor, 0.0, 1.0);

            var exponentialMs = baseMs * Math.Pow(factor, retryAttempt - 1);
            var cappedMs = Math.Min(exponentialMs, maxMs);

            var randomSample = Math.Clamp(nextRandom?.Invoke() ?? Random.Shared.NextDouble(), 0.0, 1.0);
            var jitterMultiplier = 1.0 + ((randomSample * 2.0) - 1.0) * jitter;
            var delayMs = Math.Clamp(cappedMs * jitterMultiplier, 0.0, maxMs);

            return TimeSpan.FromMilliseconds(delayMs);
        }
    }
}
