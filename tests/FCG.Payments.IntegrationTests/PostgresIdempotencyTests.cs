using System.Text.Json;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using FCG.Payments.Api.Messaging;
using FCG.Payments.Application;
using FCG.Payments.Application.Messaging;
using FCG.Payments.Application.Payments.ProcessPayment;
using FCG.Payments.Domain.Payments;
using FCG.Payments.Infrastructure;
using FCG.Payments.Infrastructure.Data.EF.Context;
using FCG.Payments.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;
using Xunit.Abstractions;
using static FCG.Payments.IntegrationTests.SnsPaymentProcessedEventPublisherTests;
using static FCG.Payments.IntegrationTests.SqsOrderPlacedConsumerTests;

namespace FCG.Payments.IntegrationTests;

public sealed class PostgresIdempotencyTests(ITestOutputHelper output) : IAsyncLifetime
{
    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FCG_PAY06_PORT")))
                Skip = "Requires the isolated container started by Run-PostgresTests.ps1";
        }
    }

    private readonly OrderPlacedEvent order = new()
    {
        EventId = Guid.NewGuid(), OrderId = Guid.NewGuid(), CorrelationId = Guid.NewGuid(),
        UserId = Guid.NewGuid(), GameId = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow,
        Price = 49.1234m, Currency = "BRL", Version = 1
    };
    private readonly FakeSqs sqs = new();
    private readonly FakeSns sns = new();
    // Use whole milliseconds so PostgreSQL can round-trip the simulated clock exactly.
    private readonly TestClock clock = new(DateTimeOffset.FromUnixTimeMilliseconds(
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AddMinutes(1));
    private readonly SaveBarrier barrier = new();
    private ServiceProvider provider = null!;

    public async Task InitializeAsync()
    {
        // Unique database per test, never use an application connection string.
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("FCG_PAY06_PORT")!),
            Username = "pay06", Password = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD"),
            Database = $"pay06_{Guid.NewGuid():N}", Pooling = false, Timeout = 5
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaymentsDatabase"] = connection.ConnectionString,
            ["RabbitMq:Enabled"] = "false", ["AWS:Messaging:Enabled"] = "true",
            ["AWS:Messaging:OrderPlacedConsumerEnabled"] = "true",
            ["AWS:Messaging:OrderPlacedQueueUrl"] = "https://sqs.invalid/orders",
            ["AWS:Messaging:PaymentProcessedTopicArn"] = "arn:aws:sns:sa-east-1:000000000000:test-payments"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPaymentsApplication();
        services.AddPaymentsInfrastructure(config);
        // Use a single explicit options registration so every scope includes the save barrier.
        services.AddScoped(_ => new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseNpgsql(connection.ConnectionString).AddInterceptors(barrier).Options);
        services.AddPaymentsMessaging(config);
        services.AddSingleton<IAmazonSQS>(sqs);
        services.AddSingleton<IAmazonSimpleNotificationService>(sns);
        services.AddSingleton<TimeProvider>(clock);
        provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await db.Database.MigrateAsync();
        output.WriteLine($"PostgreSQL {connection.Database}, migrations={(await db.Database.GetAppliedMigrationsAsync()).Count()}");
        sqs.ReadStatus = () =>
        {
            using var read = provider.CreateScope();
            return read.ServiceProvider.GetRequiredService<PaymentsDbContext>().OutboxMessages.Single().DeserializeEvent().Status;
        };
    }

    public async Task DisposeAsync()
    {
        if (provider is not null) await provider.DisposeAsync();
        sqs.Dispose();
        sns.Dispose();
    }

    private async Task<OrderPlacedProcessingResult> ReceiveAsync(OrderPlacedEvent message)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOrderPlacedEventProcessor>().ProcessAsync(message);
    }

    private async Task<ProcessPaymentResult?> DecideAsync(Guid id)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ProcessPaymentHandler>().HandleAsync(id);
    }

    private async Task<int> DispatchAsync()
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentOutboxDispatcher>().DispatchPendingAsync();
    }

    private async Task<PaymentOutboxMessage> CheckAsync(int inboxCount = 1)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var payment = await db.Payments.SingleAsync();
        Assert.Equal(order.OrderId, payment.OrderId);
        Assert.Equal(PaymentStatus.Approved, payment.Status);
        var attempt = await db.PaymentAttempts.SingleAsync();
        Assert.Equal(payment.Id, attempt.PaymentId);
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal(payment.Status, attempt.Status);
        var inbox = await db.InboxMessages.ToListAsync();
        Assert.Equal(inboxCount, inbox.Count);
        Assert.Contains(inbox, i => i.EventId == order.EventId);
        Assert.All(inbox, i => Assert.Equal("Payments.OrderPlacedConsumer", i.ConsumerName));
        var row = await db.OutboxMessages.SingleAsync();
        var result = row.DeserializeEvent();
        Assert.Equal(payment.Id, row.PaymentId);
        Assert.Equal(row.EventId, result.EventId);
        Assert.Equal(order.Price, result.Amount);
        Assert.Equal(order.UserId, result.UserId);
        Assert.Equal(order.GameId, result.GameId);
        Assert.Equal(order.CorrelationId, result.CorrelationId);
        output.WriteLine($"PAY06 payments=1 attempts=1 inbox={inbox.Count} outbox=1 event={row.EventId} dispatches={row.Attempts} published={row.PublishedAt:O} lease={row.LeaseId}");
        return row;
    }

    [PostgresFact]
    public async Task SqsResumesPendingAndRedeliversFinalAfterDeleteFailure()
    {
        var pending = await ReceiveAsync(order);
        Assert.Equal(OrderPlacedProcessingOutcome.Created, pending.Outcome);
        sqs.FailFirstDelete = true;
        sqs.Bodies.Enqueue(JsonSerializer.Serialize(order));
        sqs.Bodies.Enqueue(JsonSerializer.Serialize(order));
        var worker = provider.GetServices<IHostedService>().OfType<SqsOrderPlacedConsumer>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await worker.StartAsync(timeout.Token);
        await sqs.Waiting.Task.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(new[] { "receipt-1", "receipt-2" }, sqs.Deletes.Select(d => d.ReceiptHandle));
        Assert.Equal(1, sqs.SuccessfulDeletes);
        Assert.Equal(new[] { "Approved", "Approved" }, sqs.StatusAtDelete);
        var row = await CheckAsync();
        Assert.Null(row.PublishedAt);
        Assert.Null(row.LeaseId);
        Assert.Equal(0, row.Attempts);
    }

    [PostgresFact]
    public async Task DivergentDuplicatesKeepOriginalFinancialDataWithoutReportingConflict()
    {
        var first = await ReceiveAsync(order);
        var changed = order with { Price = 500m, GameId = Guid.NewGuid(), UserId = Guid.NewGuid() };
        var same = await ReceiveAsync(changed);
        Assert.Equal(OrderPlacedProcessingOutcome.DuplicateEvent, same.Outcome);
        var other = await ReceiveAsync(changed with { EventId = Guid.NewGuid() });
        Assert.Equal(OrderPlacedProcessingOutcome.DuplicateOrder, other.Outcome);
        Assert.Equal(first.PaymentId, other.PaymentId);
        await DecideAsync(other.PaymentId!.Value);
        await CheckAsync(2);
    }

    [PostgresFact]
    public async Task SqsLeavesLosingInsertUnacknowledgedAndRecoversOnRedelivery()
    {
        // Let another scope commit the same order after SQS read it but before its insert.
        OrderPlacedProcessingResult? winner = null;
        barrier.BeforeNextSave = async () =>
        {
            winner = await ReceiveAsync(order with { EventId = Guid.NewGuid() });
        };
        sqs.Bodies.Enqueue(JsonSerializer.Serialize(order));
        sqs.Bodies.Enqueue(JsonSerializer.Serialize(order));
        var worker = provider.GetServices<IHostedService>().OfType<SqsOrderPlacedConsumer>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await worker.StartAsync(timeout.Token);
        await sqs.Waiting.Task.WaitAsync(timeout.Token);
        await worker.StopAsync(timeout.Token);
        Assert.Equal(OrderPlacedProcessingOutcome.Created, winner?.Outcome);
        Assert.Equal("UX_Payments_OrderId", barrier.Conflict);
        Assert.Equal("receipt-2", Assert.Single(sqs.Deletes).ReceiptHandle);
        Assert.Equal(1, sqs.SuccessfulDeletes);
        await CheckAsync(2);
    }

    [PostgresFact]
    public async Task ConcurrentOrderInsertsRequireRedeliveryOfUniqueViolation()
    {
        var second = order with { EventId = Guid.NewGuid() };
        barrier.Arm();
        var lost = await CheckRaceAsync(ReceiveAsync(order), ReceiveAsync(second), "UX_Payments_OrderId");
        var retry = await ReceiveAsync(lost == 0 ? order : second);
        Assert.Equal(OrderPlacedProcessingOutcome.DuplicateOrder, retry.Outcome);
        await DecideAsync(retry.PaymentId!.Value);
        await CheckAsync(2);
    }

    [PostgresFact]
    public async Task ConcurrentSameEventOnPendingOrderHitsInboxConstraint()
    {
        var pending = await ReceiveAsync(order);
        var next = order with { EventId = Guid.NewGuid() };
        barrier.Arm();
        await CheckRaceAsync(ReceiveAsync(next), ReceiveAsync(next), "UX_InboxMessages_ConsumerName_EventId");
        Assert.Equal(OrderPlacedProcessingOutcome.DuplicateEvent, (await ReceiveAsync(next)).Outcome);
        await DecideAsync(pending.PaymentId!.Value);
        await CheckAsync(2);
    }

    [PostgresFact]
    public async Task ConcurrentDecisionsRollBackLosingAttemptAndOutbox()
    {
        var id = (await ReceiveAsync(order)).PaymentId!.Value;
        barrier.Arm();
        await CheckRaceAsync(DecideAsync(id), DecideAsync(id),
            "UX_PaymentAttempts_PaymentId_AttemptNumber", "UX_OutboxMessages_PaymentId");
        Assert.False((await DecideAsync(id))!.WasProcessed);
        await CheckAsync();
    }

    private async Task<int> CheckRaceAsync(Task first, Task second, params string[] expectedConstraints)
    {
        var failures = await Task.WhenAll(Record.ExceptionAsync(() => first), Record.ExceptionAsync(() => second));
        Assert.Single(failures, e => e is null);
        var failed = Assert.Single(failures, e => e is not null);
        var pg = Assert.IsType<PostgresException>(Assert.IsType<DbUpdateException>(failed).InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
        Assert.Contains(pg.ConstraintName, expectedConstraints);
        output.WriteLine($"PAY06 losing transaction: SQLSTATE={pg.SqlState} constraint={pg.ConstraintName}");
        return failures[0] is null ? 1 : 0;
    }

    [PostgresFact]
    public async Task AttemptNumberAndOutboxEventIdAreIndependentlyUnique()
    {
        var id = (await ReceiveAsync(order)).PaymentId!.Value;
        await DecideAsync(id);
        var row = await CheckAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        // Without Include(Attempts), AddAttempt generates number 1 again.
        var payment = await db.Payments.SingleAsync();
        payment.AddAttempt(PaymentStatus.Approved);
        await RejectDuplicateAsync("UX_PaymentAttempts_PaymentId_AttemptNumber");
        db.OutboxMessages.Add(PaymentOutboxMessage.Create(row.DeserializeEvent() with { PaymentId = Guid.NewGuid() }));
        await RejectDuplicateAsync("UX_OutboxMessages_EventId");
        await CheckAsync();

        async Task RejectDuplicateAsync(string index)
        {
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var pg = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
            Assert.Equal(index, pg.ConstraintName);
            output.WriteLine($"PAY06 SQLSTATE={pg.SqlState} constraint={pg.ConstraintName}");
            db.ChangeTracker.Clear();
        }
    }

    [PostgresFact]
    public async Task ActiveLeaseExcludesSecondDispatcher() => await RaceDispatchersAsync(false);

    [PostgresFact]
    public async Task ExpiredLeaseAllowsTwoSnsPublishesWithSameEventId() => await RaceDispatchersAsync(true);

    private async Task RaceDispatchersAsync(bool expire)
    {
        await DecideAsync((await ReceiveAsync(order)).PaymentId!.Value);
        var release = new TaskCompletionSource<PublishResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        sns.FirstResponse = release.Task;
        var first = DispatchAsync();
        try
        {
            await sns.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var leased = await CheckAsync();
            Assert.NotNull(leased.LeaseId);
            Assert.Null(leased.PublishedAt);
            Assert.Equal(clock.Now.UtcDateTime.AddMinutes(2), leased.LeaseExpiresAt);
            if (expire) clock.Now = clock.Now.AddMinutes(3);
            Assert.Equal(expire ? 1 : 0, await DispatchAsync());
        }
        finally
        {
            release.TrySetResult(new PublishResponse { HttpStatusCode = System.Net.HttpStatusCode.OK, MessageId = "first" });
        }
        Assert.Equal(expire ? 0 : 1, await first);
        Assert.Equal(0, await DispatchAsync());
        var row = await CheckAsync();
        Assert.Equal(clock.Now, row.PublishedAt);
        Assert.Null(row.LeaseId);
        Assert.Null(row.LeaseExpiresAt);
        Assert.Equal(expire ? 2 : 1, row.Attempts);
        Assert.Equal(row.Attempts, sns.Requests.Count);
        Assert.All(sns.Requests, request =>
        {
            using var json = JsonDocument.Parse(request.Message);
            Assert.Equal(row.EventId, json.RootElement.GetProperty("eventId").GetGuid());
            Assert.Equal(order.CorrelationId, json.RootElement.GetProperty("correlationId").GetGuid());
        });
    }

    // Both independent contexts must reach SaveChanges after their reads, before either can write.
    private sealed class SaveBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int remaining;
        public void Arm() => remaining = 2;
        public Func<Task>? BeforeNextSave { get; set; }
        public string? Conflict { get; private set; }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
                Conflict = pg.ConstraintName;
            return Task.CompletedTask;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (BeforeNextSave is { } save)
            {
                BeforeNextSave = null;
                await save();
            }
            if (Volatile.Read(ref remaining) > 0)
            {
                if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }
}
