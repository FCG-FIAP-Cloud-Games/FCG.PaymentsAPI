namespace FCG.Payments.Api.Messaging;

public sealed class AwsMessagingOptions
{
    public const string SectionName = "AWS:Messaging";

    public bool Enabled { get; set; }
    public string OrderPlacedQueueUrl { get; set; } = string.Empty;
    public string PaymentProcessedTopicArn { get; set; } = string.Empty;
}
