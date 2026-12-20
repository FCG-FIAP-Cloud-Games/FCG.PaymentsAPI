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

        return services;
    }
}
