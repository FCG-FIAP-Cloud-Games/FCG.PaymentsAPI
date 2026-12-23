using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using FCG.Payments.Application.Messaging;
using Microsoft.Extensions.Options;

namespace FCG.Payments.Api.Messaging;

public sealed partial class SnsPaymentProcessedEventPublisher(
    IAmazonSimpleNotificationService sns,
    IOptions<AwsMessagingOptions> options,
    ILogger<SnsPaymentProcessedEventPublisher> logger) : IPaymentProcessedEventPublisher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\Aarn:aws(?:-[a-z0-9]+)*:sns:[a-z]{2,}(?:-[a-z0-9]+)+-[0-9]+:[0-9]{12}:(?=.{1,256}\z)[a-zA-Z0-9_-]+(?:\.fifo)?\z")]
    private static partial Regex TopicArnPattern();

    internal static bool IsValidTopicArn(string? arn) =>
        !string.IsNullOrWhiteSpace(arn) && TopicArnPattern().IsMatch(arn);

    public async Task PublishAsync(PaymentProcessedEvent message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var topicArn = options.Value.PaymentProcessedTopicArn;
            if (!IsValidTopicArn(topicArn))
            {
                throw new InvalidOperationException("AWS:Messaging:PaymentProcessedTopicArn must be an SNS topic ARN.");
            }

            var request = new PublishRequest
            {
                TopicArn = topicArn,
                Message = JsonSerializer.Serialize(message, JsonOptions)
            };
            if (topicArn.EndsWith(".fifo", StringComparison.Ordinal))
            {
                request.MessageGroupId = message.OrderId.ToString();
                request.MessageDeduplicationId = message.EventId.ToString();
            }

            var response = await PublishWithinBudgetAsync(request, cancellationToken);
            if (response?.HttpStatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.MessageId))
            {
                throw new InvalidOperationException("SNS did not confirm PaymentProcessedEvent publication.");
            }

            logger.LogInformation(
                "SNS accepted PaymentProcessedEvent. EventId={EventId}, CorrelationId={CorrelationId}, MessageId={MessageId}",
                message.EventId, message.CorrelationId, response.MessageId);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(
                "SNS PaymentProcessedEvent publication failed. EventId={EventId}, CorrelationId={CorrelationId}, ErrorType={ErrorType}",
                message.EventId, message.CorrelationId, error.GetType().Name);
            throw;
        }
    }

    private async Task<PublishResponse> PublishWithinBudgetAsync(PublishRequest request, CancellationToken stoppingToken)
    {
        // One budget for the complete SDK call, including SDK retries and backoff.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(options.Value.SnsPublishTimeoutSeconds));
        try
        {
            var response = await sns.PublishAsync(request, budget.Token).WaitAsync(budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return response;
        }
        catch (OperationCanceledException error)
        {
            stoppingToken.ThrowIfCancellationRequested();
            // The dispatcher deliberately skips retry scheduling on application shutdown.
            throw new TimeoutException(budget.IsCancellationRequested
                ? "SNS publication deadline exceeded."
                : "SNS SDK cancelled publication before confirmation.", error);
        }
    }
}
