using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql.EntityFrameworkCore.PostgreSQL;

namespace GymCore.Infrastructure.Data.Resilience
{
    public sealed class TransientNpgsqlExecutionStrategyProvider
    {
        public TransientNpgsqlExecutionStrategyProvider(
            ILogger<TransientNpgsqlRetryingExecutionStrategy> logger,
            TransientDatabaseRetryOptions? retryOptions = null)
        {
            var effectiveOptions = retryOptions ?? TransientDatabaseRetryOptions.Default;

            // Cached as a single delegate instance so EF Core reuses the same internal service provider across scopes.
            CreateStrategy = dependencies => new TransientNpgsqlRetryingExecutionStrategy(dependencies, effectiveOptions, logger);
        }

        public Func<ExecutionStrategyDependencies, IExecutionStrategy> CreateStrategy { get; }
    }

    public sealed class TransientNpgsqlRetryingExecutionStrategy : NpgsqlRetryingExecutionStrategy
    {
        private readonly TransientDatabaseRetryOptions _retryOptions;
        private readonly ILogger _logger;
        private readonly Func<double>? _nextRandom;
        private TimeSpan? _pendingRetryDelay;

        public TransientNpgsqlRetryingExecutionStrategy(
            ExecutionStrategyDependencies dependencies,
            TransientDatabaseRetryOptions? retryOptions = null,
            ILogger? logger = null,
            Func<double>? nextRandom = null)
            : base(
                dependencies,
                (retryOptions ?? TransientDatabaseRetryOptions.Default).MaxRetryCount,
                (retryOptions ?? TransientDatabaseRetryOptions.Default).EffectiveMaxDelay,
                errorCodesToAdd: null)
        {
            _retryOptions = retryOptions ?? TransientDatabaseRetryOptions.Default;
            _logger = logger ?? dependencies.Logger.Logger;
            _nextRandom = nextRandom;
        }

        public override TResult Execute<TState, TResult>(
            TState state,
            Func<DbContext, TState, TResult> operation,
            Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded)
        {
            using var retryEventScope = TransientDatabaseLoggingScope.SuppressRetryEvents();

            return base.Execute(
                state,
                (context, innerState) =>
                {
                    if (ExceptionsEncountered.Count >= MaxRetryCount)
                    {
                        return operation(context, innerState);
                    }

                    using var logBuffer = TransientDatabaseLoggingScope.BeginBufferedAttempt();
                    try
                    {
                        return operation(context, innerState);
                    }
                    catch (Exception ex) when (ExceptionsEncountered.Count < MaxRetryCount && ShouldRetryOn(ex))
                    {
                        logBuffer.Discard();
                        throw;
                    }
                },
                verifySucceeded);
        }

        public override async Task<TResult> ExecuteAsync<TState, TResult>(
            TState state,
            Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
            Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
            CancellationToken cancellationToken = default)
        {
            using var retryEventScope = TransientDatabaseLoggingScope.SuppressRetryEvents();

            return await base.ExecuteAsync(
                state,
                async (context, innerState, ct) =>
                {
                    if (ExceptionsEncountered.Count >= MaxRetryCount)
                    {
                        return await operation(context, innerState, ct).ConfigureAwait(false);
                    }

                    using var logBuffer = TransientDatabaseLoggingScope.BeginBufferedAttempt();
                    try
                    {
                        return await operation(context, innerState, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested &&
                                               ExceptionsEncountered.Count < MaxRetryCount &&
                                               ShouldRetryOn(ex))
                    {
                        logBuffer.Discard();
                        throw;
                    }
                },
                verifySucceeded,
                cancellationToken).ConfigureAwait(false);
        }

        protected override bool ShouldRetryOn(Exception? exception)
        {
            if (exception is null || TransientDatabaseExceptionDetector.IsExplicitlyNonTransient(exception))
            {
                return false;
            }

            return TransientDatabaseExceptionDetector.IsTransient(exception) || base.ShouldRetryOn(exception);
        }

        protected override void OnFirstExecution()
        {
            _pendingRetryDelay = null;
            base.OnFirstExecution();
        }

        protected override TimeSpan? GetNextDelay(Exception lastException)
        {
            // EF Core appends lastException to ExceptionsEncountered before invoking GetNextDelay.
            var retryAttempt = ExceptionsEncountered.Count;
            if (retryAttempt > MaxRetryCount)
            {
                _pendingRetryDelay = null;
                return null;
            }

            var delay = _retryOptions.CalculateDelay(retryAttempt, _nextRandom);
            _pendingRetryDelay = delay;
            return delay;
        }

        protected override void OnRetry()
        {
            base.OnRetry();

            var retryAttempt = ExceptionsEncountered.Count;
            var lastException = retryAttempt > 0 ? ExceptionsEncountered[retryAttempt - 1] : null;
            var delayMs = (int)Math.Round((_pendingRetryDelay ?? TimeSpan.Zero).TotalMilliseconds);

            _logger.LogWarning(
                "Transient database connectivity error (attempt {Attempt}/{MaxAttempts}, reason={Reason}). Retrying in {DelayMs} ms.",
                retryAttempt,
                MaxRetryCount + 1,
                TransientDatabaseExceptionDetector.GetSafeReason(lastException),
                delayMs);
        }
    }
}
