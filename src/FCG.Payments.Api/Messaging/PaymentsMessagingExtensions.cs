using FCG.Payments.Application.Messaging;
using FCG.Payments.Infrastructure.Messaging;
using MassTransit;

namespace FCG.Payments.Api.Messaging;

public static class PaymentsMessagingExtensions
{
    public static IServiceCollection AddPaymentsMessaging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var rabbitEnabled = configuration.GetValue("RabbitMq:Enabled", true);
        var messaging = configuration.GetSection(AwsMessagingOptions.SectionName);
        var aws = messaging.Get<AwsMessagingOptions>() ?? new AwsMessagingOptions();
        if (rabbitEnabled && aws.Enabled)
        {
            throw new InvalidOperationException(
                "RabbitMq:Enabled and AWS:Messaging:Enabled cannot both be true. Select one transport.");
        }

        if (aws.OrderPlacedConsumerEnabled && !aws.Enabled)
        {
            throw new InvalidOperationException(
                "AWS:Messaging:OrderPlacedConsumerEnabled requires AWS:Messaging:Enabled=true.");
        }

        services.Configure<AwsMessagingOptions>(messaging);
        if (rabbitEnabled)
        {
            services.AddPaymentsRabbitMq(configuration);
        }
        else if (aws.Enabled)
        {
            services.AddPaymentsAwsMessaging(configuration, aws.OrderPlacedConsumerEnabled);
        }
        else
        {
            return services;
        }

        services.AddOptions<PaymentOutboxOptions>()
            .Bind(configuration.GetSection("PaymentOutbox"))
            .Validate(o => o.PollingIntervalSeconds is >= 1 and <= 86400 &&
                o.InitialRetrySeconds >= 1 && o.MaxRetrySeconds >= o.InitialRetrySeconds &&
                o.MaxRetrySeconds <= 86400,
                "PaymentOutbox intervals must be 1–86400 seconds and InitialRetrySeconds <= MaxRetrySeconds.")
            .ValidateOnStart();
        services.AddScoped<PaymentOutboxDispatcher>();
        services.AddHostedService<PaymentOutboxBackgroundService>();
        return services;
    }

    private static void AddPaymentsRabbitMq(this IServiceCollection services, IConfiguration configuration)
    {
        var rabbitMq = configuration.GetSection("RabbitMq");
        var hostAddress = rabbitMq["Host"] ?? "rabbitmq://localhost";
        var username = rabbitMq["Username"] ?? "kalo";
        var password = rabbitMq["Password"] ?? "kalo";

        services.AddMassTransit(registration =>
        {
            registration.AddConsumer<OrderPlacedConsumer>();
            registration.UsingRabbitMq((context, bus) =>
            {
                bus.Host(new Uri(hostAddress), host =>
                {
                    host.Username(username);
                    host.Password(password);
                });

                // Catalog publica JSON direto no exchange curto, sem MT-MessageType.
                bus.Message<OrderPlacedEvent>(message =>
                    message.SetEntityName("OrderPlacedEvent"));
                bus.Message<PaymentProcessedIntegrationEvent>(message =>
                    message.SetEntityName("PaymentProcessedEvent"));

                bus.ReceiveEndpoint(PaymentMessageTestEndpoints.OrderPlacedQueue, endpoint =>
                {
                    endpoint.PrefetchCount = 16;
                    // Somente esta entrada aceita JSON sem envelope. A saida mantem o envelope MassTransit.
                    endpoint.UseRawJsonDeserializer(RawSerializerOptions.All, isDefault: true);
                    endpoint.UseMessageRetry(retry =>
                    {
                        retry.Ignore<InvalidOrderPlacedEventException>();
                        retry.Intervals(
                            TimeSpan.FromSeconds(1),
                            TimeSpan.FromSeconds(5),
                            TimeSpan.FromSeconds(15));
                    });
                    endpoint.ConfigureConsumer<OrderPlacedConsumer>(context);
                });
            });
        });

        services.AddScoped<IPaymentProcessedEventPublisher, MassTransitPaymentProcessedEventPublisher>();
    }
}
