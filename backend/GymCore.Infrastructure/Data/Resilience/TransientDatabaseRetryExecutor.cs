using Microsoft.Extensions.Logging;

namespace GymCore.Infrastructure.Data.Resilience
{
    public static class TransientDatabaseRetryExecutor
    {
        public static async Task ExecuteAsync(
            string operationName,
            Func<CancellationToken, Task> action,
            ILogger logger,
            TransientDatabaseRetryOptions? options = null,
            TimeProvider? timeProvider = null,
            Func<double>? nextRandom = null,
            CancellationToken cancellationToken = default)
        {
            var effectiveOptions = options ?? TransientDatabaseRetryOptions.Default;
            var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
            var maxAttempts = effectiveOptions.MaxAttempts;

            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var hasRetriesRemaining = attempt < maxAttempts;
                using var logBuffer = hasRetriesRemaining
                    ? TransientDatabaseLoggingScope.BeginBufferedAttempt()
                    : null;

                try
                {
                    await action(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (hasRetriesRemaining &&
                                           !cancellationToken.IsCancellationRequested &&
                                           TransientDatabaseExceptionDetector.IsTransient(ex))
                {
                    logBuffer?.Discard();

                    var delay = effectiveOptions.CalculateDelay(attempt, nextRandom);
                    logger.LogWarning(
                        "Transient database connectivity error in {Operation} (attempt {Attempt}/{MaxAttempts}, reason={Reason}). Retrying in {DelayMs} ms.",
                        operationName,
                        attempt,
                        maxAttempts,
                        TransientDatabaseExceptionDetector.GetSafeReason(ex),
                        (int)Math.Round(delay.TotalMilliseconds));

                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, effectiveTimeProvider, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
    }
}
