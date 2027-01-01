using Xunit;

namespace OrderService.Tests.Integration;

/// <summary>
/// The test classes that need the real broker share one <see cref="OrderApiRabbitFactory"/>, and so
/// one SQL Server and one RabbitMQ container. xUnit runs the classes of a collection one after
/// another, so they don't compete for the same queues either.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SharedRabbit : ICollectionFixture<OrderApiRabbitFactory>
{
    public const string Name = "Order over RabbitMQ";
}
