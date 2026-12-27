namespace ChessApp.Backend.Services;

/// <summary>
/// Expires join requests and quick matches nobody answered in time, ends
/// solo gatherings whose time window has passed (ones with players in them stay
/// open and get a "still playing?" check every few hours instead), and turns off beacons whose time
/// is up (telling everyone, so Radars and the owner's app update). Also
/// reminds members when a gathering they planned is about to start.
/// </summary>
public class GatheringMaintenanceWorker : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GatheringMaintenanceWorker> _logger;

    public GatheringMaintenanceWorker(IServiceScopeFactory scopeFactory, ILogger<GatheringMaintenanceWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval);
        do
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                // Ask "still playing?" before deciding which gatherings stay open
                await scope.ServiceProvider.GetRequiredService<IGatheringService>().CheckStillPlayingAsync();
                var changed = await scope.ServiceProvider.GetRequiredService<IGatheringService>().ExpireStaleAsync();
                changed += await scope.ServiceProvider.GetRequiredService<IQuickMatchService>().ExpireStaleAsync();
                await scope.ServiceProvider.GetRequiredService<IGatheringService>().SendStartRemindersAsync();

                var beaconsOff = await scope.ServiceProvider.GetRequiredService<IUserService>().ExpireOldAvailabilityAsync();
                if (beaconsOff.Count > 0)
                    await scope.ServiceProvider.GetRequiredService<IGatheringNotifier>().BeaconsOffAsync(beaconsOff);

                if (changed > 0)
                    _logger.LogInformation("Expired or ended {Count} join requests and gatherings", changed);
            }
            catch (OperationCanceledException)
            {
                // Shutting down
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gathering maintenance failed");
            }
        }
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
