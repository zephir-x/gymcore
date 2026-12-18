using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using GymCore.Application.Common.Interfaces;
using GymCore.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GymCore.Api.Tests
{
    internal sealed record TestLogEntry(
        string Category,
        LogLevel Level,
        EventId EventId,
        string Message,
        Exception? Exception);

    internal static class WatchdogLogAssertions
    {
        private static readonly string[] ForbiddenKeywords =
        [
            "SocketException",
            "NpgsqlException",
            "NpgsqlOperationInProgressException",
            "OutOfMemoryException"
        ];

        public static void AssertNoWatchdogKeywords(IEnumerable<TestLogEntry> entries)
        {
            foreach (var entry in entries)
            {
                var combined = entry.Exception is null
                    ? entry.Message
                    : $"{entry.Message}\n{entry.Exception}";

                foreach (var keyword in ForbiddenKeywords)
                {
                    Assert.DoesNotContain(keyword, combined, StringComparison.Ordinal);
                }
            }
        }
    }

    internal sealed class RecordingLoggerFactory(LogLevel minLevel = LogLevel.Information) : ILoggerFactory
    {
        private readonly ConcurrentQueue<TestLogEntry> _entries = new();

        public IReadOnlyList<TestLogEntry> Entries => _entries.ToArray();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, minLevel, _entries);

        public ILogger<T> CreateLogger<T>() => new RecordingLogger<T>(minLevel, _entries);

        public void Dispose()
        {
        }
    }

    internal sealed class RecordingLogger(string category, LogLevel minLevel, ConcurrentQueue<TestLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            entries.Enqueue(new TestLogEntry(category, logLevel, eventId, formatter(state, exception), exception));
        }
    }

    internal sealed class RecordingLogger<T>(LogLevel minLevel, ConcurrentQueue<TestLogEntry> entries) : ILogger<T>
    {
        private readonly RecordingLogger _inner = new(typeof(T).FullName ?? typeof(T).Name, minLevel, entries);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    internal sealed class ManualTimeProvider(
        TimeSpan periodicInterval,
        bool autoCompleteRetryDelays = true,
        DateTimeOffset? utcNow = null) : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _periodicTimers = [];
        private readonly List<ManualTimer> _pendingRetryTimers = [];
        private readonly ConcurrentQueue<TimeSpan> _recordedRetryDelays = new();
        private readonly TaskCompletionSource _retryDelayScheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset _utcNow = utcNow ?? new DateTimeOffset(2026, 12, 18, 5, 4, 9, TimeSpan.Zero);

        public IReadOnlyList<TimeSpan> RecordedRetryDelays => _recordedRetryDelays.ToArray();

        public Task RetryDelayScheduled => _retryDelayScheduled.Task;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var isPeriodic = period == periodicInterval || dueTime == periodicInterval;
            var timer = new ManualTimer(callback, state);

            if (isPeriodic)
            {
                lock (_sync)
                {
                    _periodicTimers.Add(timer);
                }

                return timer;
            }

            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                _recordedRetryDelays.Enqueue(dueTime);
                _retryDelayScheduled.TrySetResult();
            }

            if (autoCompleteRetryDelays)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _utcNow = _utcNow.Add(dueTime);
                    timer.FireAsync();
                }
            }
            else
            {
                lock (_sync)
                {
                    _pendingRetryTimers.Add(timer);
                }
            }

            return timer;
        }

        public void TriggerPeriodicTick()
        {
            _utcNow = _utcNow.Add(periodicInterval);
            ManualTimer[] timers;
            lock (_sync)
            {
                timers = _periodicTimers.ToArray();
            }

            foreach (var timer in timers)
            {
                timer.FireAsync();
            }
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private readonly TimerCallback _callback = callback;
            private readonly object? _state = state;
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => Volatile.Read(ref _disposed) == 0;

            public void FireAsync()
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                ThreadPool.UnsafeQueueUserWorkItem(
                    static t =>
                    {
                        if (Volatile.Read(ref t._disposed) == 0)
                        {
                            t._callback(t._state);
                        }
                    },
                    this,
                    preferLocal: false);
            }

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    internal sealed class FakeServiceScopeFactory(Func<int, IApplicationDbContext> contextFactory) : IServiceScopeFactory
    {
        private int _createdScopes;
        private int _disposedScopes;

        public int CreatedScopes => Volatile.Read(ref _createdScopes);

        public int DisposedScopes => Volatile.Read(ref _disposedScopes);

        public IServiceScope CreateScope()
        {
            var attempt = Interlocked.Increment(ref _createdScopes);
            return new FakeServiceScope(contextFactory(attempt), () => Interlocked.Increment(ref _disposedScopes));
        }

        private sealed class FakeServiceScope(IApplicationDbContext context, Action onDispose) : IServiceScope
        {
            private int _disposed;

            public IServiceProvider ServiceProvider { get; } = new SingleContextServiceProvider(context);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDispose();
                }
            }
        }

        private sealed class SingleContextServiceProvider(IApplicationDbContext context) : IServiceProvider
        {
            public object? GetService(Type serviceType)
                => serviceType == typeof(IApplicationDbContext) ? context : null;
        }
    }

    internal sealed class FakeApplicationDbContext(
        Func<CancellationToken, Task<IReadOnlyList<UserSubscription>>> loadSubscriptions,
        Func<CancellationToken, Task<IReadOnlyList<TrainerSlot>>> loadSlots,
        List<Notification> notifications,
        Func<CancellationToken, Task<int>>? saveChanges = null) : IApplicationDbContext
    {
        public DbSet<User> Users => throw new NotImplementedException();
        public DbSet<UserDetails> UserDetails => throw new NotImplementedException();
        public DbSet<SubscriptionTier> SubscriptionTiers => throw new NotImplementedException();
        public DbSet<UserSubscription> UserSubscriptions { get; } = new AsyncQueryDbSet<UserSubscription>(loadSubscriptions);
        public DbSet<Room> Rooms => throw new NotImplementedException();
        public DbSet<GroupClass> GroupClasses => throw new NotImplementedException();
        public DbSet<ClassReservation> ClassReservations => throw new NotImplementedException();
        public DbSet<TrainerSlot> TrainerSlots { get; } = new AsyncQueryDbSet<TrainerSlot>(loadSlots);
        public DbSet<Notification> Notifications { get; } = new AsyncQueryDbSet<Notification>(
            _ => Task.FromResult<IReadOnlyList<Notification>>(notifications),
            notifications.Add);

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
            => saveChanges is not null ? saveChanges(cancellationToken) : Task.FromResult(1);
    }

    internal sealed class AsyncQueryDbSet<TEntity> : DbSet<TEntity>, IQueryable<TEntity>, IAsyncEnumerable<TEntity>
        where TEntity : class
    {
        private readonly AsyncQueryProvider _provider;
        private readonly Expression _expression;
        private readonly Action<TEntity>? _onAdd;

        public AsyncQueryDbSet(Func<CancellationToken, Task<IReadOnlyList<TEntity>>> loader, Action<TEntity>? onAdd = null)
        {
            _provider = new AsyncQueryProvider(loader);
            _expression = Expression.Constant(this);
            _onAdd = onAdd;
        }

        public override IEntityType EntityType => throw new NotSupportedException();

        Type IQueryable.ElementType => typeof(TEntity);

        Expression IQueryable.Expression => _expression;

        IQueryProvider IQueryable.Provider => _provider;

        public override EntityEntry<TEntity> Add(TEntity entity)
        {
            _onAdd?.Invoke(entity);
            return null!;
        }

        public override IAsyncEnumerator<TEntity> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => _provider.EnumerateAsync(_expression, cancellationToken).GetAsyncEnumerator(cancellationToken);

        IEnumerator<TEntity> IEnumerable<TEntity>.GetEnumerator() => throw new NotSupportedException();

        IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();

        private sealed class AsyncQueryProvider(Func<CancellationToken, Task<IReadOnlyList<TEntity>>> loader) : IAsyncQueryProvider
        {
            public IQueryable CreateQuery(Expression expression) => new AsyncQuery(this, expression);

            public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
                => (IQueryable<TElement>)(object)new AsyncQuery(this, expression);

            public object? Execute(Expression expression) => throw new NotSupportedException();

            public TResult Execute<TResult>(Expression expression) => throw new NotSupportedException();

            public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public async IAsyncEnumerable<TEntity> EnumerateAsync(
                Expression expression,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
            {
                var items = await loader(cancellationToken);
                var rewritten = new RootReplacingVisitor(items.AsQueryable().Expression).Visit(expression)!;
                var filtered = items.AsQueryable().Provider.CreateQuery<TEntity>(rewritten);

                foreach (var item in filtered)
                {
                    yield return item;
                }
            }
        }

        private sealed class AsyncQuery(AsyncQueryProvider provider, Expression expression) : IQueryable<TEntity>, IAsyncEnumerable<TEntity>
        {
            public Type ElementType => typeof(TEntity);
            public Expression Expression => expression;
            public IQueryProvider Provider => provider;

            public IAsyncEnumerator<TEntity> GetAsyncEnumerator(CancellationToken cancellationToken = default)
                => provider.EnumerateAsync(expression, cancellationToken).GetAsyncEnumerator(cancellationToken);

            public IEnumerator<TEntity> GetEnumerator() => throw new NotSupportedException();

            IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();
        }

        private sealed class RootReplacingVisitor(Expression replacement) : ExpressionVisitor
        {
            protected override Expression VisitConstant(ConstantExpression node)
                => node.Value is AsyncQueryDbSet<TEntity> ? replacement : base.VisitConstant(node);
        }
    }
}
