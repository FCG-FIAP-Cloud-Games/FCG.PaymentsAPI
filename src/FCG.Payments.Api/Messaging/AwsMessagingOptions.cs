namespace FCG.Payments.Api.Messaging;

public sealed class AwsMessagingOptions
{
    public const string SectionName = "AWS:Messaging";

    public bool Enabled { get; set; }
    public bool OrderPlacedConsumerEnabled { get; set; }
    public int WaitTimeSeconds { get; set; } = 20;
    public int VisibilityTimeoutSeconds { get; set; } = 60;
    public int SqsReceiveFailureDelaySeconds { get; set; } = 5;
    public int SnsPublishTimeoutSeconds { get; set; } = 30;
    public string OrderPlacedQueueUrl { get; set; } = string.Empty;
    public string PaymentProcessedTopicArn { get; set; } = string.Empty;
}
