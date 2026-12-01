using Microsoft.Extensions.Hosting;

namespace ServiceManagement.Infrastructure.BackgroundJobs;

/// <summary>
/// A background worker whose first cycle runs during start-up.
///
/// <see cref="BackgroundService.StartAsync"/> returns as soon as
/// <see cref="BackgroundService.ExecuteAsync"/> first yields, so a worker that begins with
/// an awaited cycle is still "started" while that first cycle is only half done. Anything
/// that starts the worker and immediately stops it - a test, or a host shutting down during
/// boot - then cancels the cycle part way through, and the work is silently dropped.
///
/// This base class runs the first cycle in <see cref="StartAsync"/>, so by the time the host
/// is up, one cycle has completed; later cycles stay on the timer. It also means a start-up
/// failure is reported by StartAsync rather than swallowed inside the loop.
/// </summary>
public abstract class FirstCycleBackgroundService : BackgroundService
{
    /// <summary>One unit of work. Exceptions are handled by the caller.</summary>
    protected abstract Task RunCycleAsync(CancellationToken cancellationToken);

    /// <summary>How long to wait between cycles.</summary>
    protected abstract TimeSpan Interval { get; }

    /// <summary>Logs a failed cycle and decides whether to keep going.</summary>
    protected abstract void OnCycleFailed(Exception exception);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first cycle has already run in StartAsync; this only drives the timer.
        using var timer = new PeriodicTimer(Interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            bool ticked;

            try
            {
                ticked = await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!ticked)
            {
                break;
            }

            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                OnCycleFailed(exception);
            }
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // A disabled worker must not run, and must not start a timer either.
        if (!IsEnabled)
        {
            return;
        }

        try
        {
            await RunCycleAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            // A failing first cycle must not take the host down with it; log and let the
            // timer retry, exactly as a later cycle would.
            OnCycleFailed(exception);
        }

        await base.StartAsync(cancellationToken);
    }

    /// <summary>Whether the worker should run at all for the current configuration.</summary>
    protected abstract bool IsEnabled { get; }
}
