using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NextAurora.Contracts.Events;
using NotificationService.Features;
using NSubstitute;
using Wolverine;
using Wolverine.Tracking;

namespace NotificationService.Tests.Unit;

/// <summary>
/// Sends each event through the real service and checks that a notification comes out.
///
/// <para>
/// The other tests call the handlers directly, so they pass even when Wolverine never finds
/// those handlers. That happened: the class was called <c>NotificationEventHandlers</c>, Wolverine
/// only looks at class names ending in <c>Handler</c> or <c>Consumer</c>, and every event was
/// logged as "No known handler" and dropped. Here Wolverine has to find the handler itself.
/// </para>
/// <para>
/// Only the broker and the sender are replaced. This service has no database, so the test needs
/// no container and runs with the unit tests.
/// </para>
/// </summary>
public sealed class EventDeliveryTests(NotificationApp app) : IClassFixture<NotificationApp>
{
    [Fact]
    public async Task OrderPlacedEvent_reaches_the_sender()
    {
        // ARRANGE — a new buyer per test, so the shared sender can tell the tests apart.
        var buyerId = Guid.NewGuid();
        var @event = new OrderPlacedEvent
        {
            OrderId = Guid.NewGuid(),
            BuyerId = buyerId,
            PlacedAt = DateTime.UtcNow,
            TotalAmount = 100m,
            Currency = "USD",
            Lines = []
        };

        // ACT — through Wolverine, not by calling the handler: that is the step that was broken.
        await DeliverAsync(@event);

        // ASSERT — the buyer got exactly one "Order Received".
        await AssertSentOnceAsync(buyerId, "Order Received");
    }

    [Fact]
    public async Task PaymentFailedEvent_reaches_the_sender()
    {
        // ARRANGE — a declined payment. The demo never declines one, so only this test covers the path.
        var buyerId = Guid.NewGuid();
        var @event = new PaymentFailedEvent
        {
            PaymentId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            BuyerId = buyerId,
            Reason = "card_declined",
            FailedAt = DateTime.UtcNow
        };

        // ACT — through Wolverine, not by calling the handler: that is the step that was broken.
        await DeliverAsync(@event);

        // ASSERT — the buyer got exactly one "Payment Failed".
        await AssertSentOnceAsync(buyerId, "Payment Failed");
    }

    [Fact]
    public async Task ShipmentDispatchedEvent_reaches_the_sender()
    {
        // ARRANGE — a shipment that just left.
        var buyerId = Guid.NewGuid();
        var @event = new ShipmentDispatchedEvent
        {
            ShipmentId = Guid.NewGuid(),
            OrderId = Guid.NewGuid(),
            BuyerId = buyerId,
            Carrier = "FedEx",
            TrackingNumber = "NVC-ABC123",
            DispatchedAt = DateTime.UtcNow
        };

        // ACT — through Wolverine, not by calling the handler: that is the step that was broken.
        await DeliverAsync(@event);

        // ASSERT — the buyer got exactly one "Order Shipped".
        await AssertSentOnceAsync(buyerId, "Order Shipped");
    }

    /// <summary>
    /// Runs the event through Wolverine and waits for the message its handler returns as well.
    /// Throws when no handler is found.
    /// </summary>
    private Task<ITrackedSession> DeliverAsync(object @event) =>
        app.Services.GetRequiredService<IHost>().InvokeMessageAndWaitAsync(@event);

    private Task AssertSentOnceAsync(Guid buyerId, string subject) =>
        app.Sender.Received(1).SendAsync(
            Arg.Is<string>(email => email.Contains(buyerId.ToString("N"), StringComparison.Ordinal)),
            subject,
            Arg.Any<string>(),
            "Email",
            Arg.Any<CancellationToken>());
}

/// <summary>The real service, with no broker and a sender that only records its calls.</summary>
public sealed class NotificationApp : WebApplicationFactory<Program>
{
    public INotificationSender Sender { get; } = Substitute.For<INotificationSender>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Program.cs reads both while it sets up RabbitMQ. Nothing connects to this address.
        builder.UseSetting("Wolverine:AutoProvision", "false");
        builder.UseSetting("ConnectionStrings:messaging", "amqp://guest:guest@localhost:5672");

        builder.ConfigureTestServices(services =>
        {
            services.DisableAllExternalWolverineTransports();
            services.Replace(ServiceDescriptor.Singleton(Sender));
        });
    }
}
