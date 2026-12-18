using GymCore.Application.Common.Interfaces;
using GymCore.Domain.Enums;
using GymCore.Infrastructure.Data.Resilience;
using Microsoft.EntityFrameworkCore;

namespace GymCore.Api.Workers
{
    public class GuardWorker : BackgroundService
    {
        private static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<GuardWorker> _logger;
        private readonly TimeSpan _interval;
        private readonly TransientDatabaseRetryOptions _retryOptions;
        private readonly TimeProvider _timeProvider;
        private readonly Func<double>? _nextRandom;

        public GuardWorker(IServiceScopeFactory scopeFactory, ILogger<GuardWorker> logger)
            : this(scopeFactory, logger, DefaultInterval, TransientDatabaseRetryOptions.Default, TimeProvider.System)
        {
        }

        internal GuardWorker(
            IServiceScopeFactory scopeFactory,
            ILogger<GuardWorker> logger,
            TimeSpan interval,
            TransientDatabaseRetryOptions retryOptions,
            TimeProvider timeProvider,
            Func<double>? nextRandom = null)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
            _interval = interval;
            _retryOptions = retryOptions;
            _timeProvider = timeProvider;
            _nextRandom = nextRandom;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Guard Worker running. Checking database in the background...");

            using var timer = new PeriodicTimer(_interval, _timeProvider);

            try
            {
                do
                {
                    try
                    {
                        await TransientDatabaseRetryExecutor.ExecuteAsync(
                            nameof(GuardWorker),
                            RunCycleAsync,
                            _logger,
                            _retryOptions,
                            _timeProvider,
                            _nextRandom,
                            stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "An error occurred in the Guard Worker.");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Graceful shutdown requested while waiting for the next cycle.
            }
        }

        private async Task RunCycleAsync(CancellationToken cancellationToken)
        {
            // Fresh scope per attempt prevents leaking tracked entities across cycles or retries.
            using var scope = _scopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var now = _timeProvider.GetUtcNow().UtcDateTime;

            // Tracked queries are required here because matching rows are mutated and saved below.
            var expiredSubscriptions = await context.UserSubscriptions
                .Where(s => s.Status == SubscriptionStatus.Active && s.EndDate <= now)
                .ToListAsync(cancellationToken);

            foreach (var sub in expiredSubscriptions)
            {
                sub.Expire();

                context.Notifications.Add(new GymCore.Domain.Entities.Notification(
                    sub.UserId,
                    "Subscription Expired",
                    "Your GymCore subscription has ended. Renew your plan today to keep booking classes and personal training sessions!"
                ));

                _logger.LogInformation("Subscription {SubscriptionId} for user {UserId} has been expired.", sub.Id, sub.UserId);
            }

            // Closing the 1:1 session with the Trainer
            var completedSlots = await context.TrainerSlots
                .Where(s => s.Status == SlotStatus.Booked && s.EndTime <= now)
                .ToListAsync(cancellationToken);

            foreach (var slot in completedSlots)
            {
                slot.MarkAsCompleted();

                if (slot.ClientId.HasValue)
                {
                    context.Notifications.Add(new GymCore.Domain.Entities.Notification(
                        slot.ClientId.Value,
                        "Workout Completed",
                        "Great job on your 1:1 training session today! Keep up the good work and book your next session soon."
                    ));
                }

                _logger.LogInformation("Session 1:1 (Slot {SlotId}) has been marked as completed.", slot.Id);
            }

            // We save changes if anything has been modified
            if (expiredSubscriptions.Count > 0 || completedSlots.Count > 0)
            {
                await context.SaveChangesAsync(cancellationToken);
            }
        }
    }
}