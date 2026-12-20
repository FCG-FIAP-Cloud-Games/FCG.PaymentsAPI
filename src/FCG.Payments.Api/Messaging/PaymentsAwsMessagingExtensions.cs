using Amazon.SimpleNotificationService;
using Amazon.SQS;

namespace FCG.Payments.Api.Messaging;

public static class PaymentsAwsMessagingExtensions
{
    public static IServiceCollection AddPaymentsAwsMessaging(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var messaging = configuration.GetSection(AwsMessagingOptions.SectionName);
        services.Configure<AwsMessagingOptions>(messaging);

        if (!messaging.GetValue<bool>(nameof(AwsMessagingOptions.Enabled)))
        {
            return services;
        }

        services.AddDefaultAWSOptions(configuration.GetAWSOptions());
        services.AddAWSService<IAmazonSQS>();
        services.AddAWSService<IAmazonSimpleNotificationService>();
        // PAY-05 will select the Outbox transport. Keep the existing interface binding for now.
        services.AddScoped<SnsPaymentProcessedEventPublisher>();

        if (messaging.GetValue<bool>(nameof(AwsMessagingOptions.OrderPlacedConsumerEnabled)))
        {
            services.AddOptions<AwsMessagingOptions>()
                .Validate(o => Uri.TryCreate(o.OrderPlacedQueueUrl, UriKind.Absolute, out var uri)
                    && uri.Scheme is "http" or "https", "OrderPlacedQueueUrl must be an absolute HTTP(S) URL.")
                .Validate(o => o.WaitTimeSeconds is >= 1 and <= 20, "WaitTimeSeconds must be between 1 and 20.")
                .Validate(o => o.VisibilityTimeoutSeconds is >= 1 and <= 43200,
                    "VisibilityTimeoutSeconds must be between 1 and 43200.")
                .ValidateOnStart();
            services.AddHostedService<SqsOrderPlacedConsumer>();
        }

        return services;
    }
}
