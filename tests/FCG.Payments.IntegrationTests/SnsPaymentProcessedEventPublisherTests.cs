using System.Net;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using FCG.Payments.Api.Messaging;
using FCG.Payments.Application.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FCG.Payments.IntegrationTests;

public sealed class SnsPaymentProcessedEventPublisherTests : IDisposable
{
    private const string Topic = "arn:aws:sns:sa-east-1:000000000000:test-payments";
    private readonly FakeSns sns = new();
    private readonly PaymentProcessedEvent payment = new()
    {
        EventId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), Version = 1,
        OccurredAt = new DateTimeOffset(2026, 10, 18, 15, 30, 1, TimeSpan.Zero),
        PaymentId = Guid.NewGuid(), OrderId = Guid.NewGuid(), UserId = Guid.NewGuid(),
        GameId = Guid.NewGuid(), Amount = 49.9099m, Currency = "BRL", Status = "Approved"
    };

    public void Dispose() => sns.Dispose();

    private SnsPaymentProcessedEventPublisher Publisher(string topic = Topic) =>
        new(sns, Options.Create(new AwsMessagingOptions { PaymentProcessedTopicArn = topic }),
            NullLogger<SnsPaymentProcessedEventPublisher>.Instance);

    [Theory]
    [InlineData("Approved")]
    [InlineData("Rejected")]
    public async Task PublishesExactCamelCaseContractToConfiguredTopic(string status)
    {
        var message = payment with
        {
            Status = status,
            Amount = status == "Approved" ? payment.Amount : 99999999999999.9999m
        };
        using var source = new CancellationTokenSource();
        await Publisher().PublishAsync(message, source.Token);

        var request = Assert.Single(sns.Requests);
        Assert.Equal(source.Token, sns.Token);
        Assert.Equal(Topic, request.TopicArn);
        Assert.Null(request.MessageStructure);
        Assert.Null(request.MessageGroupId);
        Assert.Null(request.MessageDeduplicationId);
        using var json = JsonDocument.Parse(request.Message);
        var body = json.RootElement;
        Assert.Equal(11, body.EnumerateObject().Count());
        Assert.Equal(message.EventId, body.GetProperty("eventId").GetGuid());
        Assert.Equal(message.CorrelationId, body.GetProperty("correlationId").GetGuid());
        Assert.Equal(message.OccurredAt, body.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.Equal(message.Version, body.GetProperty("version").GetInt32());
        Assert.Equal(message.PaymentId, body.GetProperty("paymentId").GetGuid());
        Assert.Equal(message.OrderId, body.GetProperty("orderId").GetGuid());
        Assert.Equal(message.UserId, body.GetProperty("userId").GetGuid());
        Assert.Equal(message.GameId, body.GetProperty("gameId").GetGuid());
        Assert.Equal(message.Amount, body.GetProperty("amount").GetDecimal());
        Assert.Equal(message.Currency, body.GetProperty("currency").GetString());
        Assert.Equal(status, body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task FifoUsesStableOrderAndEventIdentifiers()
    {
        await Publisher(Topic + ".fifo").PublishAsync(payment);
        var request = Assert.Single(sns.Requests);
        Assert.Equal(payment.OrderId.ToString(), request.MessageGroupId);
        Assert.Equal(payment.EventId.ToString(), request.MessageDeduplicationId);
    }

    [Fact]
    public async Task PropagatesOriginalFailureAndKeepsPayloadOnCallerRetry()
    {
        var publisher = Publisher();
        var failure = new AmazonSimpleNotificationServiceException("Unavailable");
        sns.Failure = failure;
        var error = await Assert.ThrowsAsync<AmazonSimpleNotificationServiceException>(
            () => publisher.PublishAsync(payment));
        Assert.Same(failure, error);
        var first = Assert.Single(sns.Requests);

        sns.Failure = null;
        await publisher.PublishAsync(payment);
        Assert.Equal(2, sns.Requests.Count);
        Assert.Equal(first.Message, sns.Requests[1].Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("topic")]
    [InlineData("arn:aws:sqs:sa-east-1:000000000000:orders")]
    [InlineData("arn:aws:sns:sa-east-1:123:payments")]
    [InlineData("arn:aws:sns:sa-east-1:000000000000:payments:subscription")]
    [InlineData("arn:aws:sns:sa-east-1:000000000000:")]
    public async Task RejectsInvalidTopicBeforeCallingSns(string topic)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher(topic).PublishAsync(payment));
        Assert.Empty(sns.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, null)]
    [InlineData(HttpStatusCode.OK, " ")]
    [InlineData(HttpStatusCode.InternalServerError, "message-id")]
    [InlineData(null, null)]
    public async Task UnconfirmedResponseFailsWithoutRetry(HttpStatusCode? status, string? id)
    {
        sns.Response = status.HasValue
            ? new PublishResponse { HttpStatusCode = status.Value, MessageId = id }
            : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Publisher().PublishAsync(payment));
        Assert.Single(sns.Requests);
    }

    [Fact]
    public async Task HonorsCancellationBeforeSending()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Publisher().PublishAsync(payment, new CancellationToken(true)));
        Assert.Empty(sns.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyRabbitMqIsBoundToOutbox(bool enabled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AWS:Messaging:Enabled"] = enabled.ToString()
        }).Build();
        var services = new ServiceCollection();
        services.AddPaymentsMessaging(config);
        services.AddPaymentsAwsMessaging(config);
        var registration = Assert.Single(services, d => d.ServiceType == typeof(IPaymentProcessedEventPublisher));
        Assert.Equal(typeof(MassTransitPaymentProcessedEventPublisher), registration.ImplementationType);
        Assert.Equal(enabled, services.Any(d => d.ServiceType == typeof(SnsPaymentProcessedEventPublisher)));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(SqsOrderPlacedConsumer));
    }

    private sealed class FakeSns() : AmazonSimpleNotificationServiceClient(
        new AnonymousAWSCredentials(), RegionEndpoint.SAEast1)
    {
        public List<PublishRequest> Requests { get; } = [];
        public CancellationToken Token { get; private set; }
        public Exception? Failure { get; set; }
        public PublishResponse? Response { get; set; } = new()
        {
            HttpStatusCode = HttpStatusCode.OK, MessageId = "message-id"
        };

        public override Task<PublishResponse> PublishAsync(PublishRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Token = cancellationToken;
            return Failure is null ? Task.FromResult(Response!) : Task.FromException<PublishResponse>(Failure);
        }
    }
}
