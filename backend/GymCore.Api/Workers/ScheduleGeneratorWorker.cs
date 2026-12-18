using GymCore.Application.Common.Interfaces;
using GymCore.Domain.Entities;
using GymCore.Domain.Enums;
using GymCore.Infrastructure.Data.Resilience;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GymCore.Api.Workers
{
    public class ScheduleGeneratorWorker(
        IServiceProvider serviceProvider, 
        ILogger<ScheduleGeneratorWorker> logger) : BackgroundService
    {
        // Pool of class names to be drawn
        private readonly string[] _classNames = ["HIIT Blast", "Yoga Flow", "CrossFit WOD", "Pilates Core", "Powerlifting 101", "Zumba Relax", "Kettlebell Fight"];
        
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            logger.LogInformation("Schedule Generator Worker started.");

            using var timer = new PeriodicTimer(TimeSpan.FromHours(12));

            try
            {
                do
                {
                    try
                    {
                        await TransientDatabaseRetryExecutor.ExecuteAsync(
                            nameof(ScheduleGeneratorWorker),
                            RunCycleAsync,
                            logger,
                            cancellationToken: stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "An error occurred while generating the schedule.");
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
            using var scope = serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

            // We are aiming exactly 14 days ahead (rolling window)
            var targetDate = DateTime.UtcNow.Date.AddDays(14);

            if (targetDate.DayOfWeek == DayOfWeek.Monday || targetDate.DayOfWeek == DayOfWeek.Thursday)
            {
                var alreadyGenerated = await context.GroupClasses
                    .AnyAsync(c => c.StartTime.Date == targetDate, cancellationToken);

                if (!alreadyGenerated)
                {
                    logger.LogInformation("Generating automatic schedule for {TargetDate:yyyy-MM-dd}...", targetDate);
                    await GenerateScheduleForDay(context, targetDate, cancellationToken);
                    logger.LogInformation("Schedule for {TargetDate:yyyy-MM-dd} generated successfully.", targetDate);
                }
            }
        }

        private async Task GenerateScheduleForDay(IApplicationDbContext context, DateTime targetDate, CancellationToken ct)
        {
            var random = new Random();

            var coaches = await context.Users
                .AsNoTracking()
                .Where(u => u.Role == UserRole.Coach && u.IsActive)
                .ToListAsync(ct);

            var rooms = await context.Rooms
                .AsNoTracking()
                .ToListAsync(ct);

            if (!coaches.Any() || !rooms.Any()) return;
            
            // Generating 2 group classes per week
            if (targetDate.DayOfWeek == DayOfWeek.Monday || targetDate.DayOfWeek == DayOfWeek.Thursday)
            {
                var classHours = new[] { 18 };

                foreach (var hour in classHours)
                {
                    var coach = coaches[random.Next(coaches.Count)];
                    var room = rooms[random.Next(rooms.Count)];
                    var className = _classNames[random.Next(_classNames.Length)];

                    var startTime = targetDate.AddHours(hour);
                    var endTime = startTime.AddHours(1);

                    var newClass = new GroupClass(
                        name: className,
                        coachId: coach.Id,
                        roomId: room.Id,
                        startTime: startTime,
                        endTime: endTime,
                        maxAttendees: room.MaxCapacity > 0 ? room.MaxCapacity : 15,
                        imageUrl: room.ImageUrl
                    );

                    context.GroupClasses.Add(newClass);
                }
            }
            
            // Generating 2 slots for each coach per day
            var slotHours = new[] { 8, 10, 12, 14 };

            foreach (var coach in coaches)
            {
                var selectedHours = slotHours.OrderBy(x => random.Next()).Take(2).ToList();

                foreach (var hour in selectedHours)
                {
                    var startTime = targetDate.AddHours(hour);
                    var endTime = startTime.AddHours(1);

                    var newSlot = new TrainerSlot(
                        coachId: coach.Id,
                        startTime: startTime,
                        endTime: endTime
                    );

                    context.TrainerSlots.Add(newSlot);
                }
            }

            await context.SaveChangesAsync(ct);
        }
    }
}