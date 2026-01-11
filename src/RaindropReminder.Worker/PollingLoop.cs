namespace RaindropReminder.Worker;

/// <summary>
/// Calls a service until it reports that no work is left, then waits. Each call gets its own scope and a failing call
/// is retried after a pause, which is also how the worker rides out a database restart.
/// </summary>
public class PollingLoop<TService>(
    string name, TimeSpan interval, Func<TService, CancellationToken, Task<bool>> work,
    IServiceScopeFactory scopes, ILogger<PollingLoop<TService>> logger) : BackgroundService where TService : notnull
{
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pause = interval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (await work(scope.ServiceProvider.GetRequiredService<TService>(), stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Loop {Loop} failed", name);
                pause = PauseAfterFailure;
            }

            await Task.Delay(pause, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

public static class PollingLoopExtensions
{
    public static void AddPollingLoop<TService>(
        this IServiceCollection services, string name, TimeSpan interval, Func<TService, CancellationToken, Task<bool>> work)
        where TService : notnull =>
        services.AddSingleton<IHostedService>(sp => new PollingLoop<TService>(
            name, interval, work, sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<PollingLoop<TService>>>()));
}
