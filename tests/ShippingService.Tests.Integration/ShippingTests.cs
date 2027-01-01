using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NextAurora.Contracts.Events;
using ShippingService.Domain;
using ShippingService.Features;
using ShippingService.Infrastructure.Data;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace ShippingService.Tests.Integration;

/// <summary>
/// Integration coverage for ShippingService against a real Postgres container with Wolverine's
/// external transports stubbed (see <see cref="ShippingApiFactory"/>).
///
/// <para>
/// What's proven here is exactly what unit tests can't reach: the IDOR-safe SQL predicate on
/// <c>GetShipmentByOrder</c> filtering at the database, the saga consume-side
/// <c>PaymentCompletedHandler</c> creating a Shipment over real EF + Postgres, and idempotency
/// under at-least-once delivery. Each test uses a fresh OrderId so the shared per-class container
/// stays isolated.
/// </para>
/// </summary>
public sealed class ShippingTests(ShippingApiFactory factory) : IClassFixture<ShippingApiFactory>
{
    private readonly ShippingApiFactory _factory = factory;

    [Fact]
    public async Task GetShipmentByOrder_returns_404_for_another_buyers_shipment_IDOR_safe()
    {
        // ARRANGE — Seed a shipment owned by a DIFFERENT buyer (not TestAuthHandler.BuyerId).
        // The endpoint reads NameIdentifier from JWT → passes as RequestingBuyerId → handler
        // pushes the ownership predicate INTO the EF Where clause, so non-owner rows never
        // leave the database. The endpoint translates the null result to 404 (NOT 403 — 403
        // would leak existence). This is the canonical IDOR pattern from CLAUDE.md
        // "Security Requirements → Authorization."
        var otherBuyer = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        await SeedShipmentAsync(orderId, otherBuyer);

        var client = _factory.CreateClient();

        // ACT — Authenticated as TestAuthHandler.BuyerId, request the other buyer's shipment.
        var response = await client.GetAsync(new Uri($"/api/v1/shipments/order/{orderId}", UriKind.Relative));

        // ASSERT — 404, not 403. Existence is not leaked. Without this test, the IDOR could
        // survive undetected — exactly the failure mode CLAUDE.md "Testing" warns about.
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetShipmentByOrder_returns_shipment_for_owning_buyer()
    {
        // ARRANGE — Seed a shipment owned by the authenticated buyer. The read path projects
        // to a DTO inside the IQueryable (no entity materialization), so this also exercises
        // the projection's compiled SQL against real Postgres.
        var orderId = Guid.NewGuid();
        await SeedShipmentAsync(orderId, TestAuthHandler.BuyerId);

        var client = _factory.CreateClient();

        // ACT — Authenticated buyer requests their own shipment.
        var response = await client.GetAsync(new Uri($"/api/v1/shipments/order/{orderId}", UriKind.Relative));

        // ASSERT — 200, body contains the OrderId. We don't pin the DTO type — the load-bearing
        // assertion is that the right row came back, proving the IDOR-safe predicate worked in
        // the affirmative case and the projection rendered.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(orderId.ToString());
    }

    [Fact]
    public async Task PaymentCompletedHandler_creates_shipment_and_is_idempotent()
    {
        // ARRANGE — PaymentCompletedEvent is what PaymentService publishes after a successful
        // charge. ShippingService's PaymentCompletedHandler is the consume-side saga step
        // that creates the Shipment row. We dispatch twice to verify the idempotency guard
        // under at-least-once delivery — a redelivery must not produce a duplicate Shipment.
        var orderId = Guid.NewGuid();
        var paymentEvent = new PaymentCompletedEvent
        {
            PaymentId = Guid.NewGuid(),
            OrderId = orderId,
            BuyerId = TestAuthHandler.BuyerId,
            Amount = 50m,
            Provider = "stripe-test",
            CompletedAt = DateTime.UtcNow,
        };

        var host = _factory.Services.GetRequiredService<IHost>();

        // ACT — Dispatch the event twice through Wolverine's consumer pipeline. TrackActivity
        // waits until the handler (and any cascaded outbox-staged messages) settle.
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .PublishMessageAndWaitAsync(paymentEvent);
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .PublishMessageAndWaitAsync(paymentEvent);

        // ASSERT — Exactly one Shipment for this order. Without the idempotency guard, the
        // second dispatch would either create a duplicate row or throw (DLQ noise) — both
        // visible failure modes here.
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<ShippingDbContext>();
        var count = await db.Shipments.AsNoTracking().CountAsync(s => s.OrderId == orderId);
        count.Should().Be(1);
    }

    [Fact]
    public async Task CreateShipmentCommand_is_stored_while_it_waits_so_a_crash_cannot_lose_it()
    {
        // ARRANGE — PaymentCompletedHandler only returns a CreateShipmentCommand; the next handler
        // makes the shipment. By then the event is marked handled and the broker will not send it
        // again, so the waiting command is all that is left of it. Kept only in memory, it is gone
        // when the process dies: a paid order that never ships. A lock on the table makes the
        // command wait, so the test can look at the moment a crash would hit.
        var orderId = Guid.NewGuid();
        var paymentEvent = new PaymentCompletedEvent
        {
            PaymentId = Guid.NewGuid(),
            OrderId = orderId,
            BuyerId = TestAuthHandler.BuyerId,
            Amount = 50m,
            Provider = "stripe-test",
            CompletedAt = DateTime.UtcNow,
        };

        var host = _factory.Services.GetRequiredService<IHost>();
        var runtime = _factory.Services.GetRequiredService<IWolverineRuntime>();
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<ShippingDbContext>();
        await using var tableLock = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "Shipments" IN ACCESS EXCLUSIVE MODE""");

        // ACT — Publish the event, look for the waiting command in Wolverine's message table (for
        // at most 10 seconds), then release the lock and let the step finish. A row that is already
        // Handled does not count: Wolverine writes that one when the step is done, for in-memory
        // queues too.
        var storedWhileWaiting = false;
        async Task PublishAndLookAsync(IMessageContext bus)
        {
            await bus.PublishAsync(paymentEvent);
            for (var attempt = 0; attempt < 40 && !storedWhileWaiting; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                storedWhileWaiting = (await runtime.Storage.Admin.AllIncomingAsync()).Any(e =>
                    e.MessageType == typeof(CreateShipmentCommand).FullName && e.Status != EnvelopeStatus.Handled);
            }

            await tableLock.RollbackAsync();
        }

        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync(PublishAndLookAsync);

        // ASSERT — Two invariants:
        //  1) The command was in the database before it ran. That row is what a restarted service
        //     finds and runs again.
        //  2) Storing it did not change the result: one shipment for the order.
        storedWhileWaiting.Should().BeTrue("a step that waits only in memory is lost when the process dies");
        (await db.Shipments.AsNoTracking().CountAsync(s => s.OrderId == orderId)).Should().Be(1);
    }

    [Fact]
    public async Task A_short_database_error_does_not_stop_the_shipment()
    {
        // ARRANGE — A paid order, and a database that refuses the next shipment once. The broker
        // won't send the event again, so without a retry this paid order never ships.
        var orderId = Guid.NewGuid();
        var paymentEvent = new PaymentCompletedEvent
        {
            PaymentId = Guid.NewGuid(),
            OrderId = orderId,
            BuyerId = TestAuthHandler.BuyerId,
            Amount = 50m,
            Provider = "stripe-test",
            CompletedAt = DateTime.UtcNow,
        };
        var host = _factory.Services.GetRequiredService<IHost>();
        _factory.NextSave.FailOnce();

        // ACT — Publish the event and wait for the shipment. The first retry comes after about 5
        // to 10 seconds: the pause, plus the time until Wolverine next looks for waiting messages.
        await host.MessageBus().PublishAsync(paymentEvent);
        var shipments = 0;
        for (var attempt = 0; attempt < 60 && shipments == 0; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await using var scope = _factory.CreateDbScope();
            var db = scope.ServiceProvider.GetRequiredService<ShippingDbContext>();
            shipments = await db.Shipments.AsNoTracking().CountAsync(s => s.OrderId == orderId);
        }

        // ASSERT — Two invariants:
        //  1) The save really failed once. Otherwise the shipment was made at the first attempt,
        //     and this says nothing about retries.
        //  2) There is exactly one shipment: none means the paid order never ships, two means the
        //     retry sent the goods twice.
        _factory.NextSave.Failures.Should().Be(1, "without the error this only tests the normal case");
        shipments.Should().Be(1, "a short error must delay a shipment, not lose it");
    }

    [Fact]
    public async Task ShipmentDispatchedEvent_carries_BuyerId_for_recipient_resolution()
    {
        // ARRANGE — Regression guard for issue #99: ShipmentDispatchedEvent used to lack
        // BuyerId, so NotificationService keyed the "Order Shipped" email to OrderId — an
        // identifier that can never resolve to a real inbox. The buyer's order shipped and
        // they never heard about it. The fix denormalizes BuyerId from the Shipment aggregate
        // (which has carried it since the PR #14 security review) onto the published event,
        // mirroring PaymentCompletedEvent/PaymentFailedEvent.
        var orderId = Guid.NewGuid();
        var buyerId = TestAuthHandler.BuyerId;
        var paymentEvent = new PaymentCompletedEvent
        {
            PaymentId = Guid.NewGuid(),
            OrderId = orderId,
            BuyerId = buyerId,
            Amount = 50m,
            Provider = "stripe-test",
            CompletedAt = DateTime.UtcNow,
        };

        var host = _factory.Services.GetRequiredService<IHost>();

        // ACT — Drive the consume-side saga step end-to-end: PaymentCompletedEvent →
        // PaymentCompletedHandler → CreateShipmentHandler → ShipmentDispatchedEvent.
        // TrackActivity captures everything the cascade publishes.
        var session = await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .PublishMessageAndWaitAsync(paymentEvent);

        // ASSERT — Two invariants on the published event:
        //  1) BuyerId is the BUYER from the originating payment — the identifier downstream
        //     NotificationService resolves to a recipient. Without it the notification path
        //     is silently broken (the bug this test pins).
        //  2) BuyerId is NOT the OrderId — the exact confusion the old placeholder encoded.
        var dispatched = session.Sent.SingleMessage<ShipmentDispatchedEvent>();
        dispatched.BuyerId.Should().Be(buyerId);
        dispatched.BuyerId.Should().NotBe(dispatched.OrderId);
        dispatched.OrderId.Should().Be(orderId);
    }

    private async Task SeedShipmentAsync(Guid orderId, Guid buyerId)
    {
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<ShippingDbContext>();
        var shipment = Shipment.Create(orderId, buyerId, carrier: "USPS");
        db.Shipments.Add(shipment);
        await db.SaveChangesAsync();
    }
}
