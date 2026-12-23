using Amazon.SimpleNotificationService;
using Amazon.SQS;
using FCG.Payments.Application.Messaging;
using FCG.Payments.Infrastructure.Messaging;

namespace FCG.Payments.Api.Messaging;

internal static class PaymentsAwsMessagingExtensions
{
    internal static void AddPaymentsAwsMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        bool consumerEnabled)
    {
        services.AddOptions<AwsMessagingOptions>()
            .Validate(o => o.SnsPublishTimeoutSeconds is >= 1 and <= PaymentOutboxOptions.MaxPublishSeconds,
                $"AWS:Messaging:SnsPublishTimeoutSeconds must be between 1 and {PaymentOutboxOptions.MaxPublishSeconds} seconds.")
            .Validate(o => SnsPaymentProcessedEventPublisher.IsValidTopicArn(o.PaymentProcessedTopicArn),
                "AWS:Messaging:PaymentProcessedTopicArn must be an SNS topic ARN.")
            .ValidateOnStart();
        services.AddDefaultAWSOptions(configuration.GetAWSOptions());
        services.AddAWSService<IAmazonSQS>();
        services.AddAWSService<IAmazonSimpleNotificationService>();
        services.AddScoped<IPaymentProcessedEventPublisher, SnsPaymentProcessedEventPublisher>();

        if (consumerEnabled)
        {
            services.AddOptions<AwsMessagingOptions>()
                .Validate(o => o.SqsReceiveFailureDelaySeconds is >= 1 and <= 86400,
                    "SqsReceiveFailureDelaySeconds must be between 1 and 86400.")
                .Validate(o => Uri.TryCreate(o.OrderPlacedQueueUrl, UriKind.Absolute, out var uri)
                    && uri.Scheme is "http" or "https", "OrderPlacedQueueUrl must be an absolute HTTP(S) URL.")
                .Validate(o => o.WaitTimeSeconds is >= 1 and <= 20, "WaitTimeSeconds must be between 1 and 20.")
                .Validate(o => o.VisibilityTimeoutSeconds is >= 1 and <= 43200,
                    "VisibilityTimeoutSeconds must be between 1 and 43200.");
            services.AddHostedService<SqsOrderPlacedConsumer>();
        }
    }
}
