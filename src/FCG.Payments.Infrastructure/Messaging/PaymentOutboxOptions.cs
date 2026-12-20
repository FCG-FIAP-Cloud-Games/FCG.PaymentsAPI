namespace FCG.Payments.Infrastructure.Messaging;

public sealed class PaymentOutboxOptions
{
    public const int LeaseSeconds = 120;
    public const int PublicationMarginSeconds = 30;
    public const int MaxPublishSeconds = LeaseSeconds - PublicationMarginSeconds;

    public int PollingIntervalSeconds { get; set; } = 2;
    public int InitialRetrySeconds { get; set; } = 1;
    public int MaxRetrySeconds { get; set; } = 60;
}
