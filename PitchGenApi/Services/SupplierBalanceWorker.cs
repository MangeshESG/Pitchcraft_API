namespace PitchGenApi.Services;

public sealed class SupplierBalanceWorker : BackgroundService
{
    private static readonly string[] Slugs = { "deepseek", "zerobounce", "hunter", "prospeo" };
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SupplierBalanceWorker> _logger;

    public SupplierBalanceWorker(IServiceScopeFactory scopes, ILogger<SupplierBalanceWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            foreach (var slug in Slugs)
            {
                if (stoppingToken.IsCancellationRequested) return;
                try
                {
                    using var scope = _scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<SupplierBalanceService>()
                        .RefreshAsync(slug, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex) { _logger.LogWarning(ex, "Supplier balance refresh failed for {Supplier}.", slug); }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
