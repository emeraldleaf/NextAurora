using System.Collections.Concurrent;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NextAurora.Contracts.Events;
using NSubstitute;
using PaymentService.Domain;
using PaymentService.Features;
using PaymentService.Infrastructure.Data;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PaymentService.Tests.Integration;

/// <summary>
/// Integration coverage for PaymentService's Acceptor + Gateway split, outbox, idempotency, and
/// concurrency token against a real SQL Server container with Wolverine's external transports
/// stubbed (see <see cref="PaymentApiFactory"/>).
///
/// <para>
/// Each test uses a fresh OrderId so the shared per-class container stays isolated without a DB
/// reset. What's proven here is exactly what unit tests can't reach: the full
/// <c>ProcessPaymentCommand</c> (Acceptor) → <c>PaymentProcessingRequested</c> (local queue) →
/// <c>PaymentProcessingRequestedHandler</c> (Gateway) cascade, the terminal event staged in the
/// outbox in the same transaction as the state transition, the OrderId-uniqueness idempotency
/// guard, and the <c>RowVersion</c> token — all over real EF + SQL Server.
/// </para>
/// </summary>
public sealed class PaymentProcessingTests(PaymentApiFactory factory) : IClassFixture<PaymentApiFactory>
{
    private readonly PaymentApiFactory _factory = factory;

    [Fact]
    public async Task ProcessPayment_drives_Acceptor_to_Gateway_and_completes_with_event()
    {
        // ARRANGE — A POST /api/v1/payments/process for a fresh order. The gateway stub returns
        // success, so the Gateway handler should mark the Payment Completed and publish
        // PaymentCompletedEvent. TrackActivity captures the whole local cascade the HTTP request
        // kicks off: Acceptor persists Pending + publishes PaymentProcessingRequested → Gateway
        // handler consumes it → charges (stub) → publishes PaymentCompletedEvent.
        var orderId = Guid.NewGuid();
        StubGatewaySuccess(transactionId: "stripe_txn_ok");

        var command = new ProcessPaymentCommand(orderId, Amount: 49.98m, Currency: "USD", BuyerId: TestAuthHandler.BuyerId);

        var host = _factory.Services.GetRequiredService<IHost>();
        var client = _factory.CreateClient();

        // ACT — POST through the real pipeline; wait until the cascaded messages settle.
        var session = await host.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync(_ => client.PostAsJsonAsync("/api/v1/payments/process", command));

        // ASSERT — Two invariants:
        //  1) PaymentCompletedEvent traveled through Wolverine's pipeline — proof the Gateway
        //     handler ran and published inside its transaction (outbox-staged). We read the
        //     event so the DB assertion targets THIS test's payment.
        //  2) The Payment row reached Completed in SQL Server with the gateway's transaction id —
        //     the Acceptor→Gateway split persisted Pending then transitioned to Completed.
        var completed = session.Sent.SingleMessage<PaymentCompletedEvent>();
        completed.OrderId.Should().Be(orderId);

        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId);
        payment.Status.Should().Be(PaymentStatus.Completed);
        payment.ExternalTransactionId.Should().Be("stripe_txn_ok");
    }

    [Fact]
    public async Task ProcessPayment_marks_Failed_and_publishes_PaymentFailedEvent_on_gateway_decline()
    {
        // ARRANGE — Same flow, but the gateway stub declines. The Gateway handler should mark the
        // Payment Failed and publish PaymentFailedEvent (carrying the raw reason for the audit
        // trail). Fresh order so the per-class container stays isolated.
        var orderId = Guid.NewGuid();
        _factory.Gateway
            .ProcessPaymentAsync(Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PaymentGatewayResult(Success: false, TransactionId: "", ErrorMessage: "card_declined"));

        var command = new ProcessPaymentCommand(orderId, Amount: 10m, Currency: "USD", BuyerId: TestAuthHandler.BuyerId);

        var host = _factory.Services.GetRequiredService<IHost>();
        var client = _factory.CreateClient();

        // ACT — Drive the cascade to settlement.
        var session = await host.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync(_ => client.PostAsJsonAsync("/api/v1/payments/process", command));

        // ASSERT — PaymentFailedEvent published (not Completed), and the row is Failed in the DB.
        var failed = session.Sent.SingleMessage<PaymentFailedEvent>();
        failed.OrderId.Should().Be(orderId);
        failed.Reason.Should().Be("card_declined");

        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId);
        payment.Status.Should().Be(PaymentStatus.Failed);
    }

    [Fact]
    public async Task ProcessPayment_is_idempotent_per_order_under_duplicate_requests()
    {
        // ARRANGE — Two POSTs for the SAME order id (simulating a double-submit or saga
        // redelivery that reaches the HTTP path). The Acceptor's OrderId existence check must
        // ensure exactly one Payment row is ever created — the second request returns the
        // existing payment and re-publishes its terminal event rather than charging again.
        var orderId = Guid.NewGuid();
        StubGatewaySuccess(transactionId: "stripe_txn_idem");
        var command = new ProcessPaymentCommand(orderId, Amount: 25m, Currency: "USD", BuyerId: TestAuthHandler.BuyerId);

        var host = _factory.Services.GetRequiredService<IHost>();
        var client = _factory.CreateClient();

        // ACT — First request creates + completes the payment; second hits the idempotency guard.
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync(_ => client.PostAsJsonAsync("/api/v1/payments/process", command));
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync(_ => client.PostAsJsonAsync("/api/v1/payments/process", command));

        // ASSERT — Exactly one Payment row for this order. Without the existence check (+ the
        // unique OrderId index backstop), the buyer would be charged twice.
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var count = await db.Payments.AsNoTracking().CountAsync(p => p.OrderId == orderId);
        count.Should().Be(1);
    }

    [Fact]
    public async Task ProcessPaymentCommand_is_stored_while_it_waits_so_a_crash_cannot_lose_it()
    {
        // ARRANGE — OrderPlacedHandler only returns a ProcessPaymentCommand; the next handler
        // creates the payment. By then the event is marked handled and the broker will not send it
        // again, so the waiting command is all that is left of it. Kept only in memory, it is gone
        // when the process dies: there is no Payment row for PaymentRecoveryJob to find, and the
        // order stays Placed. A lock on the table makes the command wait, so the test can look at
        // the moment a crash would hit.
        var orderId = Guid.NewGuid();
        StubGatewaySuccess(transactionId: "stripe_txn_durable");
        var orderPlaced = new OrderPlacedEvent
        {
            OrderId = orderId,
            BuyerId = TestAuthHandler.BuyerId,
            PlacedAt = DateTime.UtcNow,
            TotalAmount = 49.98m,
            Currency = "USD",
            Lines = [],
        };

        var host = _factory.Services.GetRequiredService<IHost>();
        var runtime = _factory.Services.GetRequiredService<IWolverineRuntime>();
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        await using var tableLock = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT COUNT(*) FROM Payments WITH (TABLOCKX, HOLDLOCK)");

        // ACT — Publish the event, look for the waiting command in Wolverine's message table (for
        // at most 10 seconds), then release the lock and let the chain finish. A row that is
        // already Handled does not count: Wolverine writes that one when the step is done, for
        // in-memory queues too.
        var storedWhileWaiting = false;
        async Task PublishAndLookAsync(IMessageContext bus)
        {
            await bus.PublishAsync(orderPlaced);
            for (var attempt = 0; attempt < 40 && !storedWhileWaiting; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                storedWhileWaiting = (await runtime.Storage.Admin.AllIncomingAsync()).Any(e =>
                    e.MessageType == typeof(ProcessPaymentCommand).FullName && e.Status != EnvelopeStatus.Handled);
            }

            await tableLock.RollbackAsync();
        }

        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync(PublishAndLookAsync);

        // ASSERT — Two invariants:
        //  1) The command was in the database before it ran. That row is what a restarted service
        //     finds and runs again.
        //  2) Storing it did not change the result: the payment for the order is completed.
        storedWhileWaiting.Should().BeTrue("a step that waits only in memory is lost when the process dies");
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId);
        payment.Status.Should().Be(PaymentStatus.Completed);
    }

    [Fact]
    public async Task PaymentProcessingRequested_is_stored_while_the_gateway_is_called()
    {
        // ARRANGE — The second hand-over inside this service: ProcessPaymentHandler saves the
        // Payment as Pending and publishes PaymentProcessingRequested for the slow gateway call.
        // The gateway stub stands exactly where a crash would hurt, so it looks at Wolverine's
        // message table for us. Without a row there, a restart has nothing to run again, and
        // PaymentRecoveryJob later marks a payment Failed that could have gone through.
        var orderId = Guid.NewGuid();
        var runtime = _factory.Services.GetRequiredService<IWolverineRuntime>();
        var host = _factory.Services.GetRequiredService<IHost>();
        var storedDuringTheCall = false;
        _factory.Gateway
            .ProcessPaymentAsync(Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                storedDuringTheCall = (await runtime.Storage.Admin.AllIncomingAsync()).Any(e =>
                    e.MessageType == typeof(PaymentProcessingRequested).FullName && e.Status != EnvelopeStatus.Handled);
                return new PaymentGatewayResult(Success: true, TransactionId: "stripe_txn_stored");
            });

        // ACT — Run the command and wait until the cascade settles.
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .PublishMessageAndWaitAsync(new ProcessPaymentCommand(orderId, 49.98m, "USD", TestAuthHandler.BuyerId));

        // ASSERT — The message was still in the database, not yet handled, during the call.
        storedDuringTheCall.Should().BeTrue("a step that waits only in memory is lost when the process dies");
    }

    [Fact]
    public async Task A_lost_gateway_response_is_tried_again_and_charges_once()
    {
        // ARRANGE — The worst short error there is: the provider charges the card, and then the
        // connection drops before the answer arrives. The stub does what Stripe does with an
        // idempotency key: a key it has seen gives back the first charge instead of a new one.
        var orderId = Guid.NewGuid();
        var chargesByKey = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var calls = 0;
        _factory.Gateway
            .ProcessPaymentAsync(Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var charge = chargesByKey.GetOrAdd(call.ArgAt<string>(2), _ => $"stripe_txn_{Guid.NewGuid():N}");
                if (Interlocked.Increment(ref calls) == 1)
                    throw new HttpRequestException("Simulated: charged, but the response was lost.");
                return Task.FromResult(new PaymentGatewayResult(Success: true, TransactionId: charge));
            });
        var host = _factory.Services.GetRequiredService<IHost>();

        // ACT — Publish the command and wait until the payment is no longer Pending. The first
        // retry comes after about 5 to 10 seconds: the pause, plus the time until Wolverine next
        // looks for waiting messages.
        await host.MessageBus().PublishAsync(new ProcessPaymentCommand(orderId, 49.98m, "USD", TestAuthHandler.BuyerId));
        Payment? payment = null;
        for (var attempt = 0; attempt < 60 && payment?.Status is null or PaymentStatus.Pending; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await using var scope = _factory.CreateDbScope();
            var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
            payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.OrderId == orderId);
        }

        // ASSERT — Two invariants:
        //  1) The second attempt completed the payment, with the transaction the first one made.
        //  2) Both attempts used the same key, so the card was charged once.
        payment!.Status.Should().Be(PaymentStatus.Completed, "a short error must delay a payment, not stop it");
        calls.Should().Be(2);
        chargesByKey.Should().ContainSingle("a retry with a new key would charge the card twice")
            .Which.Value.Should().Be(payment.ExternalTransactionId);
    }

    [Fact]
    public async Task Payment_RowVersion_token_rejects_concurrent_write()
    {
        // ARRANGE — Seed a Pending payment, then load it into two independent DbContext scopes.
        // Each captures the same RowVersion snapshot — simulating two replicas racing to mutate
        // the same Payment. Without the token, last-write-wins would silently corrupt state.
        var paymentId = await SeedPendingPaymentAsync();

        await using var scope1 = _factory.CreateDbScope();
        await using var scope2 = _factory.CreateDbScope();
        var db1 = scope1.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var db2 = scope2.ServiceProvider.GetRequiredService<PaymentDbContext>();

        var p1 = await db1.Payments.FirstAsync(p => p.Id == paymentId);
        var p2 = await db2.Payments.FirstAsync(p => p.Id == paymentId);

        // ACT — First write commits; SQL Server bumps the RowVersion.
        p1.MarkAsCompleted("txn_winner");
        await db1.SaveChangesAsync();

        // The second write carries the now-stale RowVersion. EF's UPDATE ... WHERE RowVersion =
        // @original matches zero rows, and EF throws.
        p2.MarkAsCompleted("txn_loser");
        var act = async () => await db2.SaveChangesAsync();

        // ASSERT — DbUpdateConcurrencyException is the signal. HTTP path → 409; Wolverine path →
        // AddConcurrencyRetry. Last-write-wins is impossible.
        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact]
    public async Task ProcessPayment_ignores_spoofed_BuyerId_in_request_body_and_uses_JWT_claim()
    {
        // ARRANGE — The IDOR vector CodeRabbit flagged: an authenticated buyer X submits a
        // ProcessPaymentCommand with a spoofed BuyerId field set to some other buyer Y. Pre-fix,
        // the endpoint trusted the body's BuyerId and the Payment row got attributed to Y.
        // Post-fix, the endpoint binds a ProcessPaymentRequest (no BuyerId on the wire) and
        // constructs the internal command with BuyerId sourced from the JWT NameIdentifier
        // claim, so the spoofed field is silently ignored by deserialization.
        //
        // We submit JSON via an anonymous object so we can include a BuyerId field that
        // ProcessPaymentRequest does not declare — System.Text.Json drops it during binding.
        var orderId = Guid.NewGuid();
        var spoofedBuyer = Guid.NewGuid();
        spoofedBuyer.Should().NotBe(TestAuthHandler.BuyerId, "the test only proves the right thing if the spoof differs from the authenticated buyer");
        StubGatewaySuccess(transactionId: "stripe_txn_idor_test");

        var spoofingBody = new
        {
            OrderId = orderId,
            Amount = 12.34m,
            Currency = "USD",
            BuyerId = spoofedBuyer,
        };

        var host = _factory.Services.GetRequiredService<IHost>();
        var client = _factory.CreateClient();

        // ACT — POST with the spoofed BuyerId in the JSON body. The endpoint binds
        // ProcessPaymentRequest (no BuyerId), reads BuyerId from the JWT, and constructs the
        // internal command with the authenticated buyer. TrackActivity waits for the Acceptor
        // → Gateway cascade to settle.
        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync(_ => client.PostAsJsonAsync("/api/v1/payments/process", spoofingBody));

        // ASSERT — Two invariants, both load-bearing:
        //  1) The Payment row's BuyerId equals TestAuthHandler.BuyerId (the authenticated buyer),
        //     NOT spoofedBuyer. Pre-fix this assertion would fail because the body's BuyerId
        //     would have been trusted. The whole point of the fix is to make the spoofed value
        //     unreachable as the canonical BuyerId.
        //  2) No Payment row exists attributed to spoofedBuyer for this OrderId. Defensive
        //     redundancy — invariant (1) implies it, but stating it explicitly makes the
        //     anti-attribution contract obvious to future readers and to a regression where the
        //     handler might somehow construct a Payment with the wrong BuyerId.
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();

        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.OrderId == orderId);
        payment.BuyerId.Should().Be(TestAuthHandler.BuyerId, "BuyerId must come from the JWT claim, not the request body");

        var spoofedExists = await db.Payments.AsNoTracking().AnyAsync(p => p.OrderId == orderId && p.BuyerId == spoofedBuyer);
        spoofedExists.Should().BeFalse("no Payment row may be attributed to the spoofed BuyerId");
    }

    private void StubGatewaySuccess(string transactionId) =>
        _factory.Gateway
            .ProcessPaymentAsync(Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PaymentGatewayResult(Success: true, TransactionId: transactionId));

    private async Task<Guid> SeedPendingPaymentAsync()
    {
        await using var scope = _factory.CreateDbScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var payment = Payment.Create(Guid.NewGuid(), TestAuthHandler.BuyerId, amount: 30m, currency: "USD", provider: "Stripe");
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment.Id;
    }
}
