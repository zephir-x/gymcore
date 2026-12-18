using System.Net.Sockets;
using GymCore.Infrastructure.Data;
using GymCore.Infrastructure.Data.Resilience;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace GymCore.Api.Tests
{
    public sealed class TransientDatabaseResilienceTests
    {
        [Theory]
        [InlineData(SocketError.TryAgain)]
        [InlineData(SocketError.TimedOut)]
        [InlineData(SocketError.HostNotFound)]
        [InlineData(SocketError.HostUnreachable)]
        [InlineData(SocketError.NetworkUnreachable)]
        [InlineData(SocketError.ConnectionRefused)]
        [InlineData(SocketError.ConnectionReset)]
        [InlineData(SocketError.WouldBlock)]
        public void Detector_TreatsTransientSocketErrorsAsTransient(SocketError error)
        {
            var exception = new SocketException((int)error);
            Assert.True(TransientDatabaseExceptionDetector.IsTransient(exception));

            var reason = TransientDatabaseExceptionDetector.GetSafeReason(exception);
            Assert.Equal($"socket:{error}", reason);
            Assert.DoesNotContain("SocketException", reason, StringComparison.Ordinal);
        }

        [Fact]
        public void Detector_RejectsNonTransientAndExplicitlyExcludedExceptions()
        {
            var transientSocket = new SocketException((int)SocketError.TryAgain);

            Assert.False(TransientDatabaseExceptionDetector.IsTransient(null));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new SocketException((int)SocketError.AccessDenied)));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new InvalidOperationException("bad state")));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new OperationCanceledException()));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new OutOfMemoryException()));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new NpgsqlOperationInProgressException(new NpgsqlCommand())));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new RetryLimitExceededException("limit", transientSocket)));
            Assert.False(TransientDatabaseExceptionDetector.IsTransient(new AggregateException(transientSocket, new OutOfMemoryException())));

            Assert.True(TransientDatabaseExceptionDetector.IsTransient(new TimeoutException("timed out")));
            Assert.True(TransientDatabaseExceptionDetector.IsTransient(new IOException("wrapped", transientSocket)));
            Assert.True(TransientDatabaseExceptionDetector.IsTransient(new NpgsqlException("wrapped", transientSocket)));
        }

        [Fact]
        public void RetryOptions_ComputesExponentialBackoffWithJitterWithinBounds()
        {
            var options = TransientDatabaseRetryOptions.Default;

            Assert.Equal(4, options.MaxAttempts);
            Assert.Equal(TimeSpan.FromSeconds(2), options.CalculateDelay(1, () => 0.5));
            Assert.Equal(TimeSpan.FromSeconds(5), options.CalculateDelay(2, () => 0.5));
            Assert.Equal(TimeSpan.FromMilliseconds(12500), options.CalculateDelay(3, () => 0.5));

            Assert.Equal(TimeSpan.FromMilliseconds(1600), options.CalculateDelay(1, () => 0.0));
            Assert.Equal(TimeSpan.FromMilliseconds(2400), options.CalculateDelay(1, () => 1.0));
            Assert.Equal(TimeSpan.FromSeconds(15), options.CalculateDelay(3, () => 1.0));

            var worstCaseTotal = Enumerable.Range(1, options.MaxRetryCount)
                .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + options.CalculateDelay(attempt, () => 1.0));
            Assert.True(worstCaseTotal < TimeSpan.FromSeconds(60));
        }

        [Fact]
        public async Task ExecutionStrategy_RetriesRawSocketExceptionAndSuppressesIntermediateEfCoreLogs()
        {
            var recordingFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(recordingFactory);
            var fastOptions = new TransientDatabaseRetryOptions(
                MaxRetryCount: 3,
                BaseDelay: TimeSpan.FromMilliseconds(1),
                MaxDelay: TimeSpan.FromMilliseconds(5),
                JitterFactor: 0.0);
            var strategyProvider = new TransientNpgsqlExecutionStrategyProvider(
                recordingFactory.CreateLogger<TransientNpgsqlRetryingExecutionStrategy>(),
                fastOptions);

            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseLoggerFactory(efLoggerFactory)
                .UseNpgsql("Host=localhost;Database=gymcore_test", npgsql => npgsql.ExecutionStrategy(strategyProvider.CreateStrategy))
                .Options;

            await using var context = new ApplicationDbContext(dbOptions);
            var strategy = Assert.IsType<TransientNpgsqlRetryingExecutionStrategy>(context.Database.CreateExecutionStrategy());
            var connLogger = efLoggerFactory.CreateLogger(DbLoggerCategory.Database.Connection.Name);

            var attempts = 0;
            var result = await strategy.ExecuteAsync(
                state: 0,
                operation: (_, _, _) =>
                {
                    attempts++;
                    if (attempts <= 2)
                    {
                        connLogger.Log(
                            LogLevel.Error,
                            RelationalEventId.ConnectionError,
                            "Connection error",
                            exception: null,
                            static (m, _) => m);
                        throw new SocketException((int)SocketError.TryAgain);
                    }

                    return Task.FromResult("ok");
                },
                verifySucceeded: null,
                cancellationToken: CancellationToken.None);

            Assert.Equal("ok", result);
            Assert.Equal(3, attempts);
            Assert.DoesNotContain(recordingFactory.Entries, e => e.Level >= LogLevel.Error);
            Assert.DoesNotContain(recordingFactory.Entries, e => e.EventId.Id == CoreEventId.ExecutionStrategyRetrying.Id);
            WatchdogLogAssertions.AssertNoWatchdogKeywords(recordingFactory.Entries);

            var warnings = recordingFactory.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
            Assert.Equal(2, warnings.Count);
            Assert.All(warnings, w => Assert.Contains("socket:TryAgain", w.Message));
        }

        [Fact]
        public async Task ExecutionStrategy_WhenRetriesExhausted_ThrowsRetryLimitExceededAndLogsFinalConnectionError()
        {
            var recordingFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(recordingFactory);
            var fastOptions = new TransientDatabaseRetryOptions(
                MaxRetryCount: 2,
                BaseDelay: TimeSpan.FromMilliseconds(1),
                MaxDelay: TimeSpan.FromMilliseconds(5),
                JitterFactor: 0.0);
            var strategyProvider = new TransientNpgsqlExecutionStrategyProvider(
                recordingFactory.CreateLogger<TransientNpgsqlRetryingExecutionStrategy>(),
                fastOptions);

            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseLoggerFactory(efLoggerFactory)
                .UseNpgsql("Host=localhost;Database=gymcore_test", npgsql => npgsql.ExecutionStrategy(strategyProvider.CreateStrategy))
                .Options;

            await using var context = new ApplicationDbContext(dbOptions);
            var strategy = context.Database.CreateExecutionStrategy();
            var connLogger = efLoggerFactory.CreateLogger(DbLoggerCategory.Database.Connection.Name);

            var attempts = 0;
            var ex = await Assert.ThrowsAsync<RetryLimitExceededException>(() => strategy.ExecuteAsync(
                state: 0,
                operation: new Func<DbContext, int, CancellationToken, Task<int>>((_, _, _) =>
                {
                    attempts++;
                    connLogger.Log(
                        LogLevel.Error,
                        RelationalEventId.ConnectionError,
                        "Connection error",
                        exception: null,
                        static (m, _) => m);
                    throw new SocketException((int)SocketError.TryAgain);
                }),
                verifySucceeded: null,
                cancellationToken: CancellationToken.None));

            Assert.Equal(3, attempts);
            Assert.IsType<SocketException>(ex.InnerException);
            Assert.Single(recordingFactory.Entries, e => e.EventId.Id == RelationalEventId.ConnectionError.Id && e.Level == LogLevel.Error);
            Assert.Equal(2, recordingFactory.Entries.Count(e => e.Level == LogLevel.Warning));
            WatchdogLogAssertions.AssertNoWatchdogKeywords(recordingFactory.Entries.Where(e => e.Level == LogLevel.Warning));
        }

        [Fact]
        public async Task ExecutionStrategy_WhenNonTransientExceptionOccurs_DoesNotRetryAndFlushesConnectionError()
        {
            var recordingFactory = new RecordingLoggerFactory(LogLevel.Information);
            var efLoggerFactory = new TransientDatabaseErrorFilteringLoggerFactory(recordingFactory);
            var fastOptions = new TransientDatabaseRetryOptions(
                MaxRetryCount: 3,
                BaseDelay: TimeSpan.FromMilliseconds(1),
                MaxDelay: TimeSpan.FromMilliseconds(5),
                JitterFactor: 0.0);
            var strategyProvider = new TransientNpgsqlExecutionStrategyProvider(
                recordingFactory.CreateLogger<TransientNpgsqlRetryingExecutionStrategy>(),
                fastOptions);

            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseLoggerFactory(efLoggerFactory)
                .UseNpgsql("Host=localhost;Database=gymcore_test", npgsql => npgsql.ExecutionStrategy(strategyProvider.CreateStrategy))
                .Options;

            await using var context = new ApplicationDbContext(dbOptions);
            var strategy = context.Database.CreateExecutionStrategy();
            var connLogger = efLoggerFactory.CreateLogger(DbLoggerCategory.Database.Connection.Name);

            var attempts = 0;
            await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.ExecuteAsync(
                state: 0,
                operation: new Func<DbContext, int, CancellationToken, Task<int>>((_, _, _) =>
                {
                    attempts++;
                    connLogger.Log(
                        LogLevel.Error,
                        RelationalEventId.ConnectionError,
                        "Connection error",
                        exception: null,
                        static (m, _) => m);
                    throw new InvalidOperationException("non-transient");
                }),
                verifySucceeded: null,
                cancellationToken: CancellationToken.None));

            Assert.Equal(1, attempts);
            Assert.DoesNotContain(recordingFactory.Entries, e => e.Level == LogLevel.Warning);
            Assert.Single(recordingFactory.Entries, e => e.EventId.Id == RelationalEventId.ConnectionError.Id && e.Level == LogLevel.Error);
        }

        [Fact]
        public void DbContextRegistration_ReusesInternalServiceProviderAcrossScopes()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TransientDatabaseErrorFilteringLoggerFactory>();
            services.AddSingleton<TransientNpgsqlExecutionStrategyProvider>();
            services.AddDbContext<ApplicationDbContext>((sp, options) =>
            {
                var efLoggerFactory = sp.GetRequiredService<TransientDatabaseErrorFilteringLoggerFactory>();
                var strategyProvider = sp.GetRequiredService<TransientNpgsqlExecutionStrategyProvider>();

                options
                    .UseLoggerFactory(efLoggerFactory)
                    .ConfigureWarnings(w => w.Throw(CoreEventId.ManyServiceProvidersCreatedWarning))
                    .UseNpgsql("Host=localhost;Database=gymcore_test", npgsql =>
                    {
                        npgsql.MigrationsAssembly("GymCore.Infrastructure");
                        npgsql.ExecutionStrategy(strategyProvider.CreateStrategy);
                    });
            });

            using var provider = services.BuildServiceProvider();
            for (var i = 0; i < 25; i++)
            {
                using var scope = provider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                _ = context.Model;
                Assert.IsType<TransientNpgsqlRetryingExecutionStrategy>(context.Database.CreateExecutionStrategy());
            }
        }
    }
}
