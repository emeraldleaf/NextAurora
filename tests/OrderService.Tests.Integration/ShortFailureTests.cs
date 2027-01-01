using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NextAurora.Contracts.Events;
using NextAurora.Contracts.Messaging;
using OrderService.Domain;
using OrderService.Infrastructure.Data;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace OrderService.Tests.Integration;

/// <summary>
/// What happens to an order when something goes wrong for a moment: the database refuses one save,
/// or two events arrive in the wrong order. Both must delay the order, not stop it.
///
/// <para>
/// <b>Why the real broker:</b> the events must come in through a listener with the durable inbox,
/// as in production. There a failed message is written back to the database with the time of its
/// next attempt, which is the part under test.
/// </para>
/// </summary>
[Collection(SharedRabbit.Name)]
public sealed class ShortFailureTests(OrderApiRabbitFactory factory)
{
    // The first retry comes after about 5 to 10 seconds, the second 30 seconds later.
    private static readonly TimeSpan TwoRetries = TimeSpan.FromSeconds(60);

    private readonly OrderApiRabbitFactory _factory = factory;

    [Fact]
    public async Task A_short_database_error_does_not_stop_the_order()
    {
        // ARRANGE — A placed order, and a database that refuses the next save of it once. The
        // broker won't send the event again, so without a retry the order stays Placed although
        // the buyer has paid.
        var orderId = await SeedPlacedOrderAsync();
        _factory.NextSave.FailOnce();

        // ACT — Send the event the way Payment does, over the broker, and wait for the order to be
        // paid. The handler's first save fails, so this waits for the retry, which comes seconds later.
        await SendAsync(MessagingQueues.OrderPayments, PaymentCompleted(orderId));
        var paid = await Polling.UntilAsync(
            async token => await GetOrderStatusAsync(orderId, token) == OrderStatus.Paid, TwoRetries);

        // ASSERT — Two invariants:
        //  1) The save really failed once. Otherwise the order was paid at the first attempt, and
        //     this says nothing about retries.
        //  2) The order went on anyway. The buyer has paid, so an order that stays Placed is lost.
        _factory.NextSave.Failures.Should().Be(1, "without the error this only tests the normal case");
        paid.Should().BeTrue("a short error must delay an order, not stop it");
    }

    [Fact]
    public async Task A_shipment_that_arrives_before_the_payment_waits_for_it()
    {
        // ARRANGE — Payment tells Order and Shipping at the same time. When Order's copy has to be
        // tried again, Shipping is done long before, and its event arrives while the order is
        // still Placed.
        var orderId = await SeedPlacedOrderAsync();
        var runtime = _factory.Services.GetRequiredService<IWolverineRuntime>();

        // ACT — Send the shipment, wait until its first attempt is over (handled, or waiting for
        // the next one), and only then send the payment.
        await SendAsync(MessagingQueues.OrderShipping, new ShipmentDispatchedEvent
        {
            ShipmentId = Guid.NewGuid(),
            OrderId = orderId,
            BuyerId = TestAuthHandler.BuyerId,
            Carrier = "UPS",
            TrackingNumber = "TEST-1",
            DispatchedAt = DateTime.UtcNow,
        });
        var shipmentTriedFirst = await Polling.UntilAsync(
            async _ => (await runtime.Storage.Admin.AllIncomingAsync()).Any(e =>
                e.MessageType!.EndsWith(nameof(ShipmentDispatchedEvent), StringComparison.Ordinal)
                && e.Status is EnvelopeStatus.Handled or EnvelopeStatus.Scheduled),
            TimeSpan.FromSeconds(20));
        await SendAsync(MessagingQueues.OrderPayments, PaymentCompleted(orderId));
        var shipped = await Polling.UntilAsync(
            async token => await GetOrderStatusAsync(orderId, token) == OrderStatus.Shipped, TwoRetries);

        // ASSERT — Two invariants:
        //  1) The shipment really came first. Otherwise this would only test the normal order.
        //  2) It was kept until the payment was in, and not dropped.
        shipmentTriedFirst.Should().BeTrue("the shipment event must be tried before the payment event is sent");
        shipped.Should().BeTrue("a shipment event that comes too early must wait, not get lost");
    }

    private static PaymentCompletedEvent PaymentCompleted(Guid orderId) => new()
    {
        PaymentId = Guid.NewGuid(),
        OrderId = orderId,
        BuyerId = TestAuthHandler.BuyerId,
        Amount = 25m,
        Provider = "stripe-test",
        CompletedAt = DateTime.UtcNow,
    };

    // Straight onto the queue this service listens to, over the broker. A plain publish would stay
    // in this process, because the handler is here too.
    private async Task SendAsync<T>(string queue, T message) =>
        await _factory.Services.GetRequiredService<IHost>().MessageBus()
            .EndpointFor(new Uri($"rabbitmq://queue/{queue}")).SendAsync(message);

    private async Task<Guid> SeedPlacedOrderAsync()
    {
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        var line = OrderLine.Create(Guid.NewGuid(), "Retry Test Product", quantity: 1, unitPrice: 25m);
        var order = Order.Create(TestAuthHandler.BuyerId, "USD", [line]);
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private async Task<OrderStatus> GetOrderStatusAsync(Guid orderId, CancellationToken ct = default)
    {
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        return await db.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).SingleAsync(ct);
    }
}
