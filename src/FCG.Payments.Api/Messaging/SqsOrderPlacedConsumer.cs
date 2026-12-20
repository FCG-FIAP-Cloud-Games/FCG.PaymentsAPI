using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using FCG.Payments.Application.Messaging;
using FCG.Payments.Application.Payments.ProcessPayment;
using FCG.Payments.Domain.Payments;
using Microsoft.Extensions.Options;

namespace FCG.Payments.Api.Messaging;

public sealed class SqsOrderPlacedConsumer(
    IAmazonSQS sqs,
    IServiceScopeFactory scopes,
    IOptions<AwsMessagingOptions> options,
    ILogger<SqsOrderPlacedConsumer> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReceiveFailureDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        while (!stoppingToken.IsCancellationRequested)
        {
            ReceiveMessageResponse response;
            try
            {
                response = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
                {
                    QueueUrl = settings.OrderPlacedQueueUrl,
                    MaxNumberOfMessages = 1,
                    WaitTimeSeconds = settings.WaitTimeSeconds,
                    VisibilityTimeout = settings.VisibilityTimeoutSeconds
                }, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("SQS receive failed. ErrorType={ErrorType}, RetryDelay={RetryDelay}",
                    error.GetType().Name, ReceiveFailureDelay);
                await Task.Delay(ReceiveFailureDelay, stoppingToken);
                continue;
            }

            foreach (var delivery in response.Messages ?? [])
            {
                stoppingToken.ThrowIfCancellationRequested();
                await ConsumeAsync(delivery, settings.OrderPlacedQueueUrl, stoppingToken);
            }
        }
    }

    private async Task ConsumeAsync(Message delivery, string queueUrl, CancellationToken token)
    {
        OrderPlacedEvent? order = null;
        var stage = "Deserialize";
        try
        {
            order = JsonSerializer.Deserialize<OrderPlacedEvent>(delivery.Body, JsonOptions)
                ?? throw new JsonException();
            OrderPlacedEventValidator.Validate(order);

            stage = "Process";
            await using var scope = scopes.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<IOrderPlacedEventProcessor>();
            var result = await processor.ProcessAsync(order, token);
            if (result.PaymentId is not Guid paymentId)
            {
                throw new InvalidOperationException("No payment found for the order.");
            }

            // A duplicate may still be pending if the previous delivery stopped after the Inbox commit.
            var handler = scope.ServiceProvider.GetRequiredService<ProcessPaymentHandler>();
            var payment = await handler.HandleAsync(paymentId, token);
            if (payment is null || payment.OrderId != order.OrderId ||
                payment.CurrentStatus is not (PaymentStatus.Approved or PaymentStatus.Rejected))
            {
                throw new InvalidOperationException("Payment finalization could not be confirmed.");
            }

            token.ThrowIfCancellationRequested();
            stage = "Delete";
            await sqs.DeleteMessageAsync(new DeleteMessageRequest
            {
                QueueUrl = queueUrl,
                ReceiptHandle = delivery.ReceiptHandle
            }, token);

            logger.LogInformation(
                "SQS OrderPlacedEvent deleted. EventId={EventId}, CorrelationId={CorrelationId}, OrderId={OrderId}, PaymentId={PaymentId}, Outcome={Outcome}, Status={Status}",
                order.EventId, order.CorrelationId, order.OrderId, paymentId, result.Outcome, payment.CurrentStatus);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogError(
                "SQS OrderPlacedEvent failed. Stage={Stage}, MessageId={MessageId}, EventId={EventId}, CorrelationId={CorrelationId}, OrderId={OrderId}, ErrorType={ErrorType}",
                stage, delivery.MessageId, order?.EventId, order?.CorrelationId, order?.OrderId, error.GetType().Name);
        }
    }
}
