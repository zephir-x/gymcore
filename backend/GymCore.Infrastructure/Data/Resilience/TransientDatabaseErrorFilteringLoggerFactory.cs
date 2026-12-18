using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace GymCore.Infrastructure.Data.Resilience
{
    public sealed class TransientDatabaseErrorFilteringLoggerFactory(ILoggerFactory innerFactory) : ILoggerFactory
    {
        private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);

        public void AddProvider(ILoggerProvider provider) => innerFactory.AddProvider(provider);

        public ILogger CreateLogger(string categoryName)
            => _loggers.GetOrAdd(categoryName, static (name, factory) => new FilteringLogger(factory.CreateLogger(name)), innerFactory);

        public void Dispose()
        {
            // The wrapped ILoggerFactory is owned and disposed by the host DI container.
        }

        private sealed class FilteringLogger(ILogger inner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
                => inner.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                // EF Core logs ExecutionStrategyRetrying (10404) at Information level with the raw exception in state.
                if (eventId.Id == CoreEventId.ExecutionStrategyRetrying.Id &&
                    TransientDatabaseLoggingScope.IsSuppressingRetryEvents)
                {
                    if (inner.IsEnabled(LogLevel.Debug))
                    {
                        var reason = TransientDatabaseExceptionDetector.GetSafeReason(ExtractException(state, exception));
                        inner.Log(
                            LogLevel.Debug,
                            eventId,
                            $"Suppressed retrying diagnostic event containing raw exception details (reason={reason}).",
                            exception: null,
                            static (message, _) => message);
                    }

                    return;
                }

                // EF Core ConnectionError (20004) and CommandError (20102) pass exception == null before interceptors run,
                // so we buffer them per retryable attempt and flush immediately unless the attempt is retried.
                if (logLevel >= LogLevel.Error &&
                    IsBufferableErrorEvent(eventId) &&
                    inner.IsEnabled(logLevel) &&
                    TransientDatabaseLoggingScope.TryBuffer(inner, logLevel, eventId, formatter(state, exception), exception))
                {
                    return;
                }

                inner.Log(logLevel, eventId, state, exception, formatter);
            }

            private static bool IsBufferableErrorEvent(EventId eventId)
            {
                return eventId.Id == RelationalEventId.ConnectionError.Id
                    || eventId.Id == RelationalEventId.CommandError.Id
                    || eventId.Id == RelationalEventId.TransactionError.Id
                    || eventId.Id == CoreEventId.QueryIterationFailed.Id
                    || eventId.Id == CoreEventId.SaveChangesFailed.Id;
            }

            private static Exception? ExtractException<TState>(TState state, Exception? exception)
            {
                if (exception is not null)
                {
                    return exception;
                }

                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                {
                    foreach (var pair in values)
                    {
                        if (pair.Value is Exception stateException)
                        {
                            return stateException;
                        }
                    }
                }

                return null;
            }
        }
    }
}
