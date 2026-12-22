namespace AsyncFileProcessing.Infrastructure.Options;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";

    public string ExchangeName { get; set; } = "file.processing.exchange";
    public string QueueName { get; set; } = "file.processing.jobs";
    public string RoutingKey { get; set; } = "file.job";

    public string RetryExchangeName { get; set; } = "file.processing.retry.exchange";
    public string RetryQueueName { get; set; } = "file.processing.retry";
    public string RetryRoutingKey { get; set; } = "file.job.retry";
    public int RetryDelayMs { get; set; } = 5000;
    public int MaxRetries { get; set; } = 3;

    public string DeadLetterExchangeName { get; set; } = "file.processing.dlx";
    public string DeadLetterQueueName { get; set; } = "file.processing.dlq";
    public string DeadLetterRoutingKey { get; set; } = "file.job.dead";

    public ushort PrefetchCount { get; set; } = 1;
}
