using FCG.Payments.Infrastructure.Messaging;
using Microsoft.Extensions.Options;

namespace FCG.Payments.Api.Messaging;

public sealed class PaymentOutboxBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<PaymentOutboxOptions> options,
    ILogger<PaymentOutboxBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollingIntervalSeconds));
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<PaymentOutboxDispatcher>();
                await dispatcher.DispatchPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError("Payment outbox polling failed. ErrorType={ErrorType}", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
