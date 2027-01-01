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

    [Fact]
    public async Task A_failed_send_is_tried_again_as_part_of_the_event()
    {
        // ARRANGE — the sender fails once for this buyer, as a mail provider does in a short outage.
        var buyerId = Guid.NewGuid();
        var attempts = 0;
        app.Sender
            .SendAsync(Arg.Is<string>(email => email.Contains(buyerId.ToString("N"), StringComparison.Ordinal)),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts == 1 ? throw new HttpRequestException("mail provider is down") : Task.CompletedTask);

        // ACT — as a message, not as a direct call: the retry rules apply to messages.
        var session = await app.Services.GetRequiredService<IHost>().TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new OrderPlacedEvent
            {
                OrderId = Guid.NewGuid(),
                BuyerId = buyerId,
                PlacedAt = DateTime.UtcNow,
                TotalAmount = 100m,
                Currency = "USD",
                Lines = []
            });

        // ASSERT — two things:
        //  1) The second attempt happened. Without a retry rule there is only one.
        //  2) No second message was involved. RabbitMQ deletes the event once its handler is done,
        //     so a send that runs later, from a queue in memory, is lost when it fails.
        attempts.Should().Be(2);
        session.Executed.MessagesOf<SendNotificationRequest>().Should().BeEmpty();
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
