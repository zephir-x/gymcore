using Microsoft.Extensions.Logging;

namespace GymCore.Infrastructure.Data.Resilience
{
    public static class TransientDatabaseLoggingScope
    {
        private static readonly AsyncLocal<BufferedAttemptScope?> CurrentBuffer = new();
        private static readonly AsyncLocal<int> RetryEventSuppressionDepth = new();

        public static bool IsSuppressingRetryEvents => RetryEventSuppressionDepth.Value > 0;

        public static BufferedAttemptScope BeginBufferedAttempt()
        {
            var scope = new BufferedAttemptScope(CurrentBuffer.Value);
            CurrentBuffer.Value = scope;
            return scope;
        }

        public static IDisposable SuppressRetryEvents()
        {
            var previousDepth = RetryEventSuppressionDepth.Value;
            RetryEventSuppressionDepth.Value = previousDepth + 1;
            return new RetryEventSuppressionScope(previousDepth);
        }

        internal static bool TryBuffer(
            ILogger targetLogger,
            LogLevel logLevel,
            EventId eventId,
            string formattedMessage,
            Exception? exception)
        {
            var buffer = CurrentBuffer.Value;
            if (buffer is null)
            {
                return false;
            }

            return buffer.TryAdd(new BufferedLogEntry(targetLogger, logLevel, eventId, formattedMessage, exception));
        }

        public sealed class BufferedAttemptScope : IDisposable
        {
            private readonly BufferedAttemptScope? _previous;
            private readonly object _syncRoot = new();
            private List<BufferedLogEntry>? _entries;
            private bool _discarded;
            private bool _disposed;

            internal BufferedAttemptScope(BufferedAttemptScope? previous)
            {
                _previous = previous;
            }

            public void Discard()
            {
                lock (_syncRoot)
                {
                    _discarded = true;
                    _entries?.Clear();
                }
            }

            internal bool TryAdd(BufferedLogEntry entry)
            {
                lock (_syncRoot)
                {
                    if (_disposed || _discarded)
                    {
                        return false;
                    }

                    _entries ??= [];
                    _entries.Add(entry);
                    return true;
                }
            }

            public void Dispose()
            {
                List<BufferedLogEntry>? entriesToFlush = null;

                lock (_syncRoot)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    if (!_discarded && _entries is { Count: > 0 })
                    {
                        entriesToFlush = _entries;
                        _entries = null;
                    }
                }

                CurrentBuffer.Value = _previous;

                if (entriesToFlush is null)
                {
                    return;
                }

                foreach (var entry in entriesToFlush)
                {
                    entry.Logger.Log(
                        entry.LogLevel,
                        entry.EventId,
                        entry.Message,
                        entry.Exception,
                        static (message, _) => message);
                }
            }
        }

        internal readonly record struct BufferedLogEntry(
            ILogger Logger,
            LogLevel LogLevel,
            EventId EventId,
            string Message,
            Exception? Exception);

        private sealed class RetryEventSuppressionScope(int previousDepth) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                RetryEventSuppressionDepth.Value = previousDepth;
            }
        }
    }
}
