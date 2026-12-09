using Monitorer.Services;

namespace Monitorer.BackgroundServices;

/// <summary>
/// Every 10 minutes: downloads the endoflife.date release data of distributions that are new (e.g. a new VM or
/// container) or whose data is older than Eol:RefreshHours. Most runs download nothing.
/// </summary>
public class EolBackgroundService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(10);
    /// <summary>First run shortly after startup, so the first agent fetches have delivered their OS data.</summary>
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EolBackgroundService> _logger;

    public EolBackgroundService(IServiceScopeFactory scopeFactory, ILogger<EolBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunOnce(loadOnly: true, stoppingToken);   // cached data for the pages right away
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        using var timer = new PeriodicTimer(Tick);
        do
        {
            await RunOnce(loadOnly: false, stoppingToken);
        }
        while (await WaitForNextTick(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextTick(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try { return await timer.WaitForNextTickAsync(stoppingToken); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task RunOnce(bool loadOnly, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<EolRefreshService>();
            if (loadOnly)
                await service.LoadCache();
            else
                await service.RunDue(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "OS end-of-life data update failed");
        }
    }
}
