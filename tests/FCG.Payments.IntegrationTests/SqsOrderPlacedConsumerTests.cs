using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using FCG.Payments.Api.Messaging;
using FCG.Payments.Application.Abstractions.Repositories;
using FCG.Payments.Application.Messaging;
using FCG.Payments.Application.Payments.ProcessPayment;
using FCG.Payments.Domain.Payments;
using FCG.Payments.Infrastructure.Data.EF.Context;
using FCG.Payments.Infrastructure.Messaging;
using FCG.Payments.Infrastructure.Payments;
using FCG.Payments.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FCG.Payments.IntegrationTests;

public sealed class SqsOrderPlacedConsumerTests : IAsyncLifetime
{
    private const string QueueUrl = "https://sqs.invalid/orders";
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly FakeSqs sqs = new();
    private readonly OrderPlacedEvent order = new()
    {
        EventId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(), OrderId = Guid.NewGuid(),
        GameId = Guid.NewGuid(), UserId = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow,
        Version = 1, Price = 50m, Currency = "BRL"
    };

    private PaymentsDbContext OpenDb() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlite(connection).Options);

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        await using var db = OpenDb();
        await db.Database.EnsureCreatedAsync();
        sqs.ReadStatus = () =>
        {
            using var check = OpenDb();
            return check.OutboxMessages.Single().DeserializeEvent().Status;
        };
    }

    public async Task DisposeAsync()
    {
        sqs.Dispose();
        await connection.DisposeAsync();
    }

    private const string RawOrder = """
        {
          "eventId": "11111111-1111-4111-8111-111111111111",
          "correlationId": "22222222-2222-4222-8222-222222222222",
          "occurredAt": "2026-10-18T15:30:00.123-03:00",
          "version": 1,
          "orderId": "33333333-3333-4333-8333-333333333333",
          "userId": "44444444-4444-4444-8444-444444444444",
          "gameId": "55555555-5555-4555-8555-555555555555",
          "price": 100.0001,
          "currency": "BRL"
        }
        """;

    [Theory]
    [InlineData(false, "Approved")]
    [InlineData(true, "Rejected")]
    public async Task DeletesOnlyAfterDecisionAndOutbox(bool camelCase, string status)
    {
        var json = camelCase ? RawOrder : JsonSerializer.Serialize(order);
        await RunAsync(json);

        var request = sqs.Receives.First();
        Assert.Equal(QueueUrl, request.QueueUrl);
        Assert.Equal(1, request.MaxNumberOfMessages);
        Assert.Equal(12, request.WaitTimeSeconds);
        Assert.Equal(90, request.VisibilityTimeout);
        var delete = Assert.Single(sqs.Deletes);
        Assert.Equal(QueueUrl, delete.QueueUrl);
        Assert.Equal("receipt-1", delete.ReceiptHandle);
        Assert.Equal(status, Assert.Single(sqs.StatusAtDelete));
        await using var db = OpenDb();
        var payment = await db.Payments.SingleAsync();
        var inbox = await db.InboxMessages.SingleAsync();
        Assert.Equal(status, payment.Status.ToString());
        Assert.Equal("Payments.OrderPlacedConsumer", inbox.ConsumerName);
        if (camelCase)
        {
            using var document = JsonDocument.Parse(RawOrder);
            var input = document.RootElement;
            Assert.Equal(input.GetProperty("eventId").GetGuid(), inbox.EventId);
            Assert.Equal(input.GetProperty("correlationId").GetGuid(), payment.CorrelationId);
            Assert.Equal(input.GetProperty("orderId").GetGuid(), payment.OrderId);
            Assert.Equal(input.GetProperty("userId").GetGuid(), payment.UserId);
            Assert.Equal(input.GetProperty("gameId").GetGuid(), payment.GameId);
            Assert.Equal(input.GetProperty("price").GetDecimal(), payment.Amount);
            Assert.Equal(input.GetProperty("currency").GetString(), payment.Currency);
        }
    }

    [Theory]
    [InlineData("eventId", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("correlationId", "\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("version", "0")]
    [InlineData("occurredAt", "\"18/10/2026 15:30\"")]
    [InlineData("price", "true")]
    public async Task InvalidOrderFieldPreventsPersistenceAndDelete(string field, string value)
    {
        var input = System.Text.Json.Nodes.JsonNode.Parse(RawOrder)!.AsObject();
        input[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        await RunAsync(input.ToJsonString());
        Assert.Empty(sqs.Deletes);
        await using var db = OpenDb();
        Assert.False(await db.InboxMessages.AnyAsync());
        Assert.False(await db.Payments.AnyAsync());
        Assert.False(await db.OutboxMessages.AnyAsync());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task InvalidBodyIsNotDeleted(string body)
    {
        await RunAsync(body);
        Assert.Empty(sqs.Deletes);
        await using var db = OpenDb();
        Assert.False(await db.InboxMessages.AnyAsync());
    }

    [Fact]
    public async Task OutboxWriteFailureLeavesPendingPaymentWithoutDelete()
    {
        await using var db = OpenDb();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_outbox BEFORE INSERT ON OutboxMessages BEGIN SELECT RAISE(ABORT, 'failure'); END;");
        await RunAsync(JsonSerializer.Serialize(order));
        Assert.Empty(sqs.Deletes);
        Assert.Equal(PaymentStatus.Pending, (await db.Payments.SingleAsync()).Status);
        Assert.False(await db.PaymentAttempts.AnyAsync());
        Assert.False(await db.OutboxMessages.AnyAsync());
    }

    [Fact]
    public async Task DuplicatePendingResumesAfterInboxCommit()
    {
        await using (var db = OpenDb())
        {
            await new OrderPlacedEventProcessor(db).ProcessAsync(order);
        }
        await RunAsync(JsonSerializer.Serialize(order));
        Assert.Single(sqs.Deletes);
        Assert.Equal("Approved", Assert.Single(sqs.StatusAtDelete));
        await AssertSingleDecisionAsync();
    }

    [Fact]
    public async Task DuplicateWithoutMatchingPaymentIsNotDeleted()
    {
        await using (var db = OpenDb())
        {
            db.InboxMessages.Add(new PaymentInboxMessage(order.EventId,
                OrderPlacedEventProcessor.ConsumerName, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }
        await RunAsync(JsonSerializer.Serialize(order));
        Assert.Empty(sqs.Deletes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizedRedeliveryUsesNewReceiptWithoutRepeatingDecision(bool firstDeleteFails)
    {
        sqs.FailFirstDelete = firstDeleteFails;
        var json = JsonSerializer.Serialize(order);
        await RunAsync(json, json);
        Assert.Equal(new[] { "receipt-1", "receipt-2" }, sqs.Deletes.Select(d => d.ReceiptHandle));
        Assert.Equal(firstDeleteFails ? 1 : 2, sqs.SuccessfulDeletes);
        await AssertSingleDecisionAsync();
    }

    private async Task AssertSingleDecisionAsync()
    {
        await using var db = OpenDb();
        Assert.Equal(1, await db.InboxMessages.CountAsync());
        Assert.Equal(1, await db.PaymentAttempts.CountAsync());
        Assert.Equal(1, await db.OutboxMessages.CountAsync());
        Assert.Equal(PaymentStatus.Approved, (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task TemporaryReceiveFailureWaitsThenResumesConsumption()
    {
        sqs.FailFirstReceive = true;
        await RunAsync(JsonSerializer.Serialize(order));
        Assert.True(sqs.RetryDelay >= TimeSpan.FromMilliseconds(950));
        Assert.Equal(3, sqs.Receives.Count);
        Assert.Equal("receipt-2", Assert.Single(sqs.Deletes).ReceiptHandle);
        await AssertSingleDecisionAsync();
    }

    [Fact]
    public async Task StopCancelsLongPoll()
    {
        await RunAsync();
        Assert.True(sqs.PollToken.IsCancellationRequested);
        Assert.Single(sqs.Receives);
        Assert.Empty(sqs.Deletes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void DisabledConsumerIsNotRegisteredForEitherTransport(bool aws, bool consumer)
    {
        var config = Configuration(aws, consumer);
        var services = new ServiceCollection();
        services.AddPaymentsMessaging(config);
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(SqsOrderPlacedConsumer));
        Assert.Contains(services, d => d.ImplementationType == typeof(PaymentOutboxBackgroundService));
        Assert.Equal(!aws, services.Any(d => d.ImplementationType == typeof(MassTransitPaymentProcessedEventPublisher)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConsumerRequiresAwsEvenWhenRabbitMqIsDisabled(bool rabbit)
    {
        var config = Configuration(false, true);
        config["RabbitMq:Enabled"] = rabbit.ToString();
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPaymentsMessaging(config));
        Assert.Contains("OrderPlacedConsumerEnabled", error.Message);
    }

    private static IConfiguration Configuration(bool aws, bool consumer) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:Enabled"] = (!aws).ToString(),
            ["AWS:Messaging:PaymentProcessedTopicArn"] = "arn:aws:sns:sa-east-1:000000000000:test-payments",
            ["AWS:Messaging:Enabled"] = aws.ToString(),
            ["AWS:Messaging:OrderPlacedConsumerEnabled"] = consumer.ToString(),
            ["AWS:Messaging:OrderPlacedQueueUrl"] = QueueUrl,
            ["AWS:Messaging:WaitTimeSeconds"] = "12",
            ["AWS:Messaging:SqsReceiveFailureDelaySeconds"] = "1",
            ["AWS:Messaging:VisibilityTimeoutSeconds"] = "90"
        }).Build();

    private async Task RunAsync(params string[] bodies)
    {
        foreach (var body in bodies) sqs.Bodies.Enqueue(body);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPaymentsMessaging(Configuration(true, true));
        services.AddSingleton<IAmazonSQS>(sqs);
        services.AddScoped(_ => OpenDb());
        services.AddScoped<IOrderPlacedEventProcessor, OrderPlacedEventProcessor>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IPaymentProcessedEventOutbox, PaymentProcessedEventOutbox>();
        services.AddSingleton<IPaymentSimulationStrategy>(new AmountBasedPaymentSimulationStrategy(100m));
        services.AddScoped<ProcessPaymentHandler>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var worker = provider.GetServices<IHostedService>().OfType<SqsOrderPlacedConsumer>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        await sqs.Waiting.Task.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.True(worker.ExecuteTask!.IsCompleted);
    }

    internal sealed class FakeSqs() : AmazonSQSClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public Queue<string> Bodies { get; } = new();
        public List<ReceiveMessageRequest> Receives { get; } = [];
        public List<DeleteMessageRequest> Deletes { get; } = [];
        public List<string> StatusAtDelete { get; } = [];
        public Func<string> ReadStatus { get; set; } = null!;
        public bool FailFirstDelete { get; set; }
        public bool FailFirstReceive { get; set; }
        private readonly System.Diagnostics.Stopwatch retryClock = new();
        public TimeSpan RetryDelay { get; private set; }
        public int SuccessfulDeletes { get; private set; }
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken PollToken { get; private set; }

        public override async Task<ReceiveMessageResponse> ReceiveMessageAsync(
            ReceiveMessageRequest request, CancellationToken cancellationToken = default)
        {
            Receives.Add(request);
            if (FailFirstReceive && Receives.Count == 1)
            {
                retryClock.Start();
                throw new AmazonSQSException("Unavailable");
            }
            if (FailFirstReceive && Receives.Count == 2) RetryDelay = retryClock.Elapsed;
            if (Bodies.TryDequeue(out var body))
            {
                return new ReceiveMessageResponse
                {
                    Messages = [new Message { Body = body, ReceiptHandle = $"receipt-{Receives.Count}" }]
                };
            }
            PollToken = cancellationToken;
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ReceiveMessageResponse();
        }

        public override Task<DeleteMessageResponse> DeleteMessageAsync(
            DeleteMessageRequest request, CancellationToken cancellationToken = default)
        {
            Deletes.Add(request);
            StatusAtDelete.Add(ReadStatus());
            if (FailFirstDelete && Deletes.Count == 1) throw new AmazonSQSException("Unavailable");
            SuccessfulDeletes++;
            return Task.FromResult(new DeleteMessageResponse());
        }
    }
}
