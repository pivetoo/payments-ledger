using RabbitMQ.Client;

namespace PaymentsLedger.Worker.Messaging;

/// <summary>
/// Keeps a background service connected to RabbitMQ. Whenever the connection or the work fails, everything
/// is closed and built again from the start, so there is only one recovery path to reason about.
/// </summary>
public abstract class RabbitMqService(IConnectionFactory connectionFactory, WorkerOptions options, ILogger logger)
    : BackgroundService
{
    protected WorkerOptions Options { get; } = options;

    protected ILogger Logger { get; } = logger;

    /// <summary>Runs until the connection is no longer usable or the service stops.</summary>
    protected abstract Task RunAsync(IConnection connection, CancellationToken cancellationToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await connectionFactory.CreateConnectionAsync(
                    GetType().Name, stoppingToken);
                await RunAsync(connection, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "{Service} was interrupted and will reconnect", GetType().Name);
            }

            await Task.Delay(Options.ReconnectDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
