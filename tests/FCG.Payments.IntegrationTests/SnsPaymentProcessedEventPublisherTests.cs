using System.Net;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using FCG.Payments.Api.Messaging;
using FCG.Payments.Application.Messaging;
using FCG.Payments.Infrastructure;
using FCG.Payments.Infrastructure.Data.EF.Context;
using FCG.Payments.Infrastructure.Messaging;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        Assert.True(sns.Token.CanBeCanceled);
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
        Assert.Matches(@"T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", body.GetProperty("occurredAt").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt32());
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
    public async Task ShutdownCancelsInFlightPublishWithoutReportingTimeout()
    {
        using var shutdown = new CancellationTokenSource();
        sns.FirstResponse = new TaskCompletionSource<PublishResponse>().Task;
        var publication = Publisher().PublishAsync(payment, shutdown.Token);
        await sns.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdown.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        Assert.Equal(shutdown.Token, error.CancellationToken);
        Assert.True(sns.Token.IsCancellationRequested);
        Assert.Single(sns.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(91)]
    [InlineData(120)]
    public void RejectsTimeoutOutsideLeaseBudget(int seconds)
    {
        var config = Configuration(false, true);
        config["AWS:Messaging:SnsPublishTimeoutSeconds"] = seconds.ToString();
        var services = new ServiceCollection();
        services.AddPaymentsMessaging(config);
        using var provider = services.BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.Contains("SnsPublishTimeoutSeconds", error.Message);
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
    public void SelectedTransportHasOnePublisherAndOneWorker(bool enabled)
    {
        var config = Configuration(!enabled, enabled);
        var services = new ServiceCollection();
        services.AddPaymentsInfrastructure(config);
        services.AddPaymentsMessaging(config);
        var registration = Assert.Single(services, d => d.ServiceType == typeof(IPaymentProcessedEventPublisher));
        Assert.Equal(enabled ? typeof(SnsPaymentProcessedEventPublisher) :
            typeof(MassTransitPaymentProcessedEventPublisher), registration.ImplementationType);
        Assert.Single(services, d => d.ServiceType == typeof(PaymentOutboxDispatcher));
        Assert.Single(services, d => d.ImplementationType == typeof(PaymentOutboxBackgroundService));
        Assert.Equal(!enabled, services.Any(d => d.ServiceType == typeof(MassTransit.IBus)));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(SqsOrderPlacedConsumer));
    }

    private static IConfiguration Configuration(bool rabbit, bool aws, string arn = Topic) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:Enabled"] = rabbit.ToString(),
            ["AWS:Messaging:Enabled"] = aws.ToString(),
            ["AWS:Messaging:PaymentProcessedTopicArn"] = arn
        }).Build();

    [Fact]
    public void BothTransportsFailBeforeWorkerRegistration()
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddPaymentsMessaging(Configuration(true, true)));
        Assert.Contains("RabbitMq:Enabled", error.Message);
        Assert.Contains("AWS:Messaging:Enabled", error.Message);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService));
    }

    [Theory]
    [InlineData("")]
    [InlineData("arn:aws:sqs:sa-east-1:000000000000:orders")]
    public async Task InvalidSnsArnPreventsHostStartup(string arn)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddPaymentsMessaging(Configuration(false, true, arn));
        builder.Services.AddSingleton<IAmazonSimpleNotificationService>(sns);
        using var host = builder.Build();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("PaymentProcessedTopicArn", error.Message);
        Assert.Empty(sns.Requests);
    }

    [Fact]
    public async Task DisabledMessagingLeavesOutboxPending()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var config = Configuration(false, false, "");
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddPaymentsInfrastructure(config);
        builder.Services.AddPaymentsMessaging(config);
        builder.Services.AddScoped(_ => OpenDb(connection));
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Assert.Null(services.GetService<IPaymentProcessedEventPublisher>());
        Assert.Null(services.GetService<PaymentOutboxDispatcher>());
        Assert.Empty(services.GetServices<IHostedService>().OfType<PaymentOutboxBackgroundService>());
        var db = services.GetRequiredService<PaymentsDbContext>();
        await SeedAsync(db);
        await host.StartAsync();
        await host.StopAsync();
        var row = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Null(row.PublishedAt);
        Assert.Equal(0, row.Attempts);
    }

    private static PaymentsDbContext OpenDb(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlite(connection).Options);

    private async Task SeedAsync(PaymentsDbContext db)
    {
        await db.Database.EnsureCreatedAsync();
        db.OutboxMessages.Add(PaymentOutboxMessage.Create(payment));
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("unavailable")]
    [InlineData("unconfirmed")]
    [InlineData("timeout")]
    [InlineData("sdk-cancelled")]
    [InlineData("prolonged")]
    public async Task DispatcherOnlyMarksConfirmedEventsAndRetriesWithOriginalIds(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var clock = new TestClock(payment.OccurredAt);
        var config = Configuration(false, true);
        config["AWS:Messaging:SnsPublishTimeoutSeconds"] = "1";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPaymentsInfrastructure(config);
        services.AddPaymentsMessaging(config);
        services.AddSingleton<IAmazonSimpleNotificationService>(sns);
        services.AddSingleton<TimeProvider>(clock);
        services.AddScoped(_ => OpenDb(connection));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await SeedAsync(db);
        var dispatcher = scope.ServiceProvider.GetRequiredService<PaymentOutboxDispatcher>();
        var confirmed = sns.Response;
        if (scenario == "timeout") sns.FirstResponse = new TaskCompletionSource<PublishResponse>().Task;
        if (scenario == "sdk-cancelled") sns.Failure = new TaskCanceledException();
        if (scenario == "prolonged")
        {
            sns.Failure = new AmazonSimpleNotificationServiceException("Unavailable");
            var delays = new[] { 1, 2, 4, 8, 16, 32, 60, 60 };
            for (var i = 0; i < delays.Length; i++)
            {
                Assert.Equal(0, await dispatcher.DispatchPendingAsync());
                var row = await db.OutboxMessages.AsNoTracking().SingleAsync();
                Assert.Null(row.PublishedAt);
                Assert.Null(row.LeaseId);
                Assert.Equal(payment.EventId, row.EventId);
                Assert.Equal(i + 1, row.Attempts);
                Assert.Equal(clock.Now.UtcDateTime.AddSeconds(delays[i]), row.NextAttemptAt);
                Assert.Equal(0, await dispatcher.DispatchPendingAsync());
                Assert.Equal(i + 1, sns.Requests.Count);
                clock.Now = clock.Now.AddSeconds(delays[i]);
            }
            sns.Failure = null;
        }
        if (scenario == "unavailable") sns.Failure = new AmazonSimpleNotificationServiceException("Unavailable");
        if (scenario == "unconfirmed") sns.Response = new PublishResponse { HttpStatusCode = HttpStatusCode.OK };

        if (scenario is not ("success" or "prolonged"))
        {
            Assert.Equal(0, await dispatcher.DispatchPendingAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            if (scenario == "timeout") Assert.True(sns.Token.IsCancellationRequested);
            var pending = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Null(pending.PublishedAt);
            Assert.Equal(1, pending.Attempts);
            Assert.Null(pending.LeaseId);
            Assert.Null(pending.LeaseExpiresAt);
            Assert.Equal(clock.Now.UtcDateTime.AddSeconds(1), pending.NextAttemptAt);
            sns.Failure = null;
            sns.Response = confirmed;
            Assert.Equal(0, await dispatcher.DispatchPendingAsync());
            Assert.Single(sns.Requests);
            clock.Now = clock.Now.AddSeconds(1);
        }

        Assert.Equal(1, await dispatcher.DispatchPendingAsync());
        Assert.Equal(0, await dispatcher.DispatchPendingAsync());
        var published = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(clock.Now, published.PublishedAt);
        Assert.Null(published.LeaseId);
        Assert.Null(published.LeaseExpiresAt);
        Assert.Equal(scenario switch { "success" => 1, "prolonged" => 9, _ => 2 }, published.Attempts);
        Assert.Equal(published.Attempts, sns.Requests.Count);
        Assert.All(sns.Requests, request =>
        {
            Assert.Equal(Topic, request.TopicArn);
            using var json = JsonDocument.Parse(request.Message);
            Assert.Equal(payment.EventId, json.RootElement.GetProperty("eventId").GetGuid());
            Assert.Equal(payment.CorrelationId, json.RootElement.GetProperty("correlationId").GetGuid());
        });
    }

    internal sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class FakeSns() : AmazonSimpleNotificationServiceClient(
        new AnonymousAWSCredentials(), RegionEndpoint.SAEast1)
    {
        public List<PublishRequest> Requests { get; } = [];
        public CancellationToken Token { get; private set; }
        public Exception? Failure { get; set; }
        public Task<PublishResponse>? FirstResponse { get; set; }
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PublishResponse? Response { get; set; } = new()
        {
            HttpStatusCode = HttpStatusCode.OK, MessageId = "message-id"
        };

        public override Task<PublishResponse> PublishAsync(PublishRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            Token = cancellationToken;
            FirstRequest.TrySetResult();
            if (Requests.Count == 1 && FirstResponse is not null) return FirstResponse;
            return Failure is null ? Task.FromResult(Response!) : Task.FromException<PublishResponse>(Failure);
        }
    }
}
