using System.Net.Sockets;
using GymCore.Api.Workers;
using GymCore.Domain.Entities;
using GymCore.Domain.Enums;
using GymCore.Infrastructure.Data;
using GymCore.Infrastructure.Data.Resilience;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace GymCore.Api.Tests
{
    public sealed class GuardWorkerTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
        private static readonly DateTimeOffset FixedNow = new(2026, 12, 18, 5, 4, 9, TimeSpan.Zero);

        [Fact]
        public async Task ExecuteAsync_WhenTransientSocketExceptionRecovers_RetriesWithoutErrorOrWatchdogKeywords()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(loggerFactory);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, utcNow: FixedNow);
            var retryOptions = TransientDatabaseRetryOptions.Default;

            var expiredSub = new UserSubscription(Guid.NewGuid(), Guid.NewGuid(), FixedNow.UtcDateTime.AddMonths(-1), FixedNow.UtcDateTime.AddMinutes(-5));
            var completedSlot = new TrainerSlot(Guid.NewGuid(), FixedNow.UtcDateTime.AddHours(-2), FixedNow.UtcDateTime.AddHours(-1));
            completedSlot.Book(Guid.NewGuid());
            var notifications = new List<Notification>();
            var saveCount = 0;
            var cycleSucceeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var scopeFactory = new FakeServiceScopeFactory(attempt => new FakeApplicationDbContext(
                loadSubscriptions: _ =>
                {
                    if (attempt <= 2)
                    {
                        var socketEx = new SocketException((int)SocketError.TryAgain);
                        EmitEfCoreFailureLogs(efLoggerFactory, socketEx);
                        throw socketEx;
                    }

                    return Task.FromResult<IReadOnlyList<UserSubscription>>([expiredSub]);
                },
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([completedSlot]),
                notifications: notifications,
                saveChanges: _ =>
                {
                    saveCount++;
                    cycleSucceeded.TrySetResult();
                    return Task.FromResult(4);
                }));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, retryOptions, timeProvider, () => 0.5);
            using var cts = new CancellationTokenSource();

            await worker.StartAsync(cts.Token);
            await cycleSucceeded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(3, scopeFactory.CreatedScopes);
            Assert.Equal(3, scopeFactory.DisposedScopes);
            Assert.Equal(1, saveCount);
            Assert.Equal(SubscriptionStatus.Expired, expiredSub.Status);
            Assert.Equal(SlotStatus.Completed, completedSlot.Status);
            Assert.Equal(2, notifications.Count);

            Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], timeProvider.RecordedRetryDelays);

            var entries = loggerFactory.Entries;
            Assert.DoesNotContain(entries, e => e.Level >= LogLevel.Error);
            WatchdogLogAssertions.AssertNoWatchdogKeywords(entries);

            var warnings = entries.Where(e => e.Level == LogLevel.Warning).ToList();
            Assert.Equal(2, warnings.Count);
            Assert.Contains("1/4", warnings[0].Message);
            Assert.Contains("TryAgain", warnings[0].Message);
            Assert.Contains("2/4", warnings[1].Message);
            Assert.Contains("TryAgain", warnings[1].Message);
        }

        [Fact]
        public async Task ExecuteAsync_WhenTransientSocketExceptionExhaustsRetries_LogsErrorAndKeepsWorkerAlive()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(loggerFactory);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, utcNow: FixedNow);
            var retryOptions = TransientDatabaseRetryOptions.Default;

            var firstCycleExhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondCycleRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var scopeFactory = new FakeServiceScopeFactory(attempt => new FakeApplicationDbContext(
                loadSubscriptions: _ =>
                {
                    if (attempt <= 4)
                    {
                        var socketEx = new SocketException((int)SocketError.TryAgain);
                        EmitEfCoreFailureLogs(efLoggerFactory, socketEx);
                        if (attempt == 4)
                        {
                            firstCycleExhausted.TrySetResult();
                        }

                        throw socketEx;
                    }

                    secondCycleRan.TrySetResult();
                    return Task.FromResult<IReadOnlyList<UserSubscription>>([]);
                },
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([]),
                notifications: []));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, retryOptions, timeProvider, () => 0.5);
            using var cts = new CancellationTokenSource();

            await worker.StartAsync(cts.Token);
            await firstCycleExhausted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => loggerFactory.Entries.Any(e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error));

            Assert.Equal(4, scopeFactory.CreatedScopes);
            Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(12500)], timeProvider.RecordedRetryDelays);
            Assert.NotNull(worker.ExecuteTask);
            Assert.False(worker.ExecuteTask.IsCompleted);

            var warnings = loggerFactory.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
            Assert.Equal(3, warnings.Count);
            WatchdogLogAssertions.AssertNoWatchdogKeywords(warnings);

            var workerErrors = loggerFactory.Entries
                .Where(e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error)
                .ToList();
            var workerError = Assert.Single(workerErrors);
            Assert.IsType<SocketException>(workerError.Exception);

            // Final attempt EF Core error logs (20004 and 10100) are preserved.
            Assert.Single(loggerFactory.Entries, e => e.EventId.Id == RelationalEventId.ConnectionError.Id && e.Level == LogLevel.Error);
            Assert.Single(loggerFactory.Entries, e => e.EventId.Id == CoreEventId.QueryIterationFailed.Id && e.Level == LogLevel.Error);

            // Worker continues running and handles the next scheduled cycle.
            timeProvider.TriggerPeriodicTick();
            await secondCycleRan.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
            Assert.Equal(5, scopeFactory.CreatedScopes);
            Assert.Equal(5, scopeFactory.DisposedScopes);
        }

        [Fact]
        public async Task ExecuteAsync_WhenNonTransientExceptionOccurs_DoesNotRetryAndFlushesErrorLogsImmediately()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(loggerFactory);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, utcNow: FixedNow);
            var retryOptions = TransientDatabaseRetryOptions.Default;

            var scopeFactory = new FakeServiceScopeFactory(_ => new FakeApplicationDbContext(
                loadSubscriptions: _ =>
                {
                    var ex = new InvalidOperationException("Unexpected schema error");
                    EmitEfCoreFailureLogs(efLoggerFactory, ex);
                    throw ex;
                },
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([]),
                notifications: []));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, retryOptions, timeProvider, () => 0.5);
            using var cts = new CancellationTokenSource();

            await worker.StartAsync(cts.Token);
            await WaitUntilAsync(() => loggerFactory.Entries.Any(e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error));

            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(1, scopeFactory.CreatedScopes);
            Assert.Equal(1, scopeFactory.DisposedScopes);
            Assert.Empty(timeProvider.RecordedRetryDelays);
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Level == LogLevel.Warning);

            var workerError = Assert.Single(loggerFactory.Entries, e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error);
            Assert.IsType<InvalidOperationException>(workerError.Exception);

            // Buffered EF Core error logs must be flushed immediately when a non-transient failure occurs.
            Assert.Single(loggerFactory.Entries, e => e.EventId.Id == RelationalEventId.ConnectionError.Id && e.Level == LogLevel.Error);
            Assert.Single(loggerFactory.Entries, e => e.EventId.Id == CoreEventId.QueryIterationFailed.Id && e.Level == LogLevel.Error);
        }

        [Fact]
        public async Task ExecuteAsync_WhenStoppingTokenCanceledDuringQuery_StopsImmediatelyWithoutRetryOrError()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, utcNow: FixedNow);
            using var cts = new CancellationTokenSource();

            var scopeFactory = new FakeServiceScopeFactory(_ => new FakeApplicationDbContext(
                loadSubscriptions: async ct =>
                {
                    await cts.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                    return [];
                },
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([]),
                notifications: []));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, TransientDatabaseRetryOptions.Default, timeProvider, () => 0.5);

            await worker.StartAsync(cts.Token);
            Assert.NotNull(worker.ExecuteTask);
            await worker.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(1, scopeFactory.CreatedScopes);
            Assert.Equal(1, scopeFactory.DisposedScopes);
            Assert.Empty(timeProvider.RecordedRetryDelays);
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task ExecuteAsync_WhenStoppingTokenCanceledDuringRetryDelay_StopsImmediatelyWithoutExtraRetry()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, autoCompleteRetryDelays: false, utcNow: FixedNow);
            using var cts = new CancellationTokenSource();

            var scopeFactory = new FakeServiceScopeFactory(_ => new FakeApplicationDbContext(
                loadSubscriptions: _ => throw new SocketException((int)SocketError.TryAgain),
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([]),
                notifications: []));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, TransientDatabaseRetryOptions.Default, timeProvider, () => 0.5);

            await worker.StartAsync(cts.Token);
            await timeProvider.RetryDelayScheduled.WaitAsync(TimeSpan.FromSeconds(5));
            await worker.StopAsync(CancellationToken.None);

            Assert.NotNull(worker.ExecuteTask);
            await worker.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, scopeFactory.CreatedScopes);
            Assert.Equal(1, scopeFactory.DisposedScopes);
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Level >= LogLevel.Error);
            WatchdogLogAssertions.AssertNoWatchdogKeywords(loggerFactory.Entries);
        }

        [Fact]
        public async Task ExecuteAsync_WhenRetryLimitExceededExceptionIsThrown_DoesNotMultiplyRetries()
        {
            var loggerFactory = new RecordingLoggerFactory(LogLevel.Information);
            var workerLogger = loggerFactory.CreateLogger<GuardWorker>();
            var timeProvider = new ManualTimeProvider(Interval, utcNow: FixedNow);

            var scopeFactory = new FakeServiceScopeFactory(_ => new FakeApplicationDbContext(
                loadSubscriptions: _ => throw new RetryLimitExceededException(
                    "The maximum number of retries (3) was exceeded.",
                    new SocketException((int)SocketError.TryAgain)),
                loadSlots: _ => Task.FromResult<IReadOnlyList<TrainerSlot>>([]),
                notifications: []));

            var worker = new GuardWorker(scopeFactory, workerLogger, Interval, TransientDatabaseRetryOptions.Default, timeProvider, () => 0.5);
            using var cts = new CancellationTokenSource();

            await worker.StartAsync(cts.Token);
            await WaitUntilAsync(() => loggerFactory.Entries.Any(e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error));
            await cts.CancelAsync();
            await worker.StopAsync(CancellationToken.None);

            Assert.Equal(1, scopeFactory.CreatedScopes);
            Assert.Empty(timeProvider.RecordedRetryDelays);
            Assert.DoesNotContain(loggerFactory.Entries, e => e.Level == LogLevel.Warning);

            var error = Assert.Single(loggerFactory.Entries, e => e.Category == typeof(GuardWorker).FullName && e.Level == LogLevel.Error);
            var retryLimitEx = Assert.IsType<RetryLimitExceededException>(error.Exception);
            Assert.IsType<SocketException>(retryLimitEx.InnerException);
        }

        private static void EmitEfCoreFailureLogs(ILoggerFactory efLoggerFactory, Exception exception)
        {
            // Mirrors EF Core 9: ConnectionError (20004) passes exception == null with no exception in state.
            efLoggerFactory.CreateLogger(DbLoggerCategory.Database.Connection.Name).Log(
                LogLevel.Error,
                RelationalEventId.ConnectionError,
                new KeyValuePair<string, object?>[]
                {
                    new("database", "gymcore_db"),
                    new("server", "gymcore_postgres")
                },
                exception: null,
                static (_, _) => "An error occurred using the connection to database 'gymcore_db' on server 'gymcore_postgres'.");

            // Mirrors EF Core 9: QueryIterationFailed (10100) passes exception == null and puts the exception in state["error"].
            efLoggerFactory.CreateLogger(DbLoggerCategory.Query.Name).Log(
                LogLevel.Error,
                CoreEventId.QueryIterationFailed,
                new KeyValuePair<string, object?>[]
                {
                    new("contextType", typeof(ApplicationDbContext)),
                    new("error", exception)
                },
                exception: null,
                (_, _) => $"An exception occurred while iterating over the results of a query.{Environment.NewLine}{exception}");
        }

        private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("Timed out waiting for expected condition.");
                }

                await Task.Delay(10);
            }
        }
    }
}
