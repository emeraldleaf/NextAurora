using System.Globalization;
using NextAurora.Contracts.Events;

namespace NotificationService.Features;

/// <summary>
/// Three event handlers in one class. Each one turns an event from another service into a
/// <see cref="SendNotificationRequest"/> and sends it through <see cref="SendNotificationHandler"/>.
///
/// <para>
/// <b>Why it sends here</b> and doesn't return the request for Wolverine to run next: that next
/// step would wait in memory only, and RabbitMQ deletes an event once its handler is done. A send
/// that failed after that was lost. Now the event is done when the notification is sent.
/// Program.cs has the retry rules.
/// </para>
///
/// <para>
/// <b>Why merged:</b> each handler is pure event-to-command mapping with no state and no
/// branching beyond string formatting. Splitting them into separate classes would be uniform
/// with the saga services (OrderService) but doesn't earn its keep here. If one of these grows
/// real logic (lookup against a user-prefs cache, channel selection, A/B copy), promote it
/// back into its own file at that point.
/// </para>
/// <para>
/// <b>Placeholder recipient lookup:</b> the emails below are deterministic fakes derived from
/// the event's IDs. There used to be an <c>IRecipientResolver</c> abstraction with a stub
/// implementation that returned the same shape — deleted because the stub didn't enforce any
/// contract that mattered. When a real recipient lookup lands (gRPC to a user service, local
/// cache hydrated from <c>UserCreated</c> events), introduce the seam then.
/// </para>
/// <para>
/// <b>Keep the name ending in <c>Handler</c>.</b> Wolverine only finds classes whose name ends in
/// <c>Handler</c> or <c>Consumer</c>. This one was called <c>NotificationEventHandlers</c>, so
/// every event was dropped. <c>HandlerNamingTests</c> checks the names in all services. (A name
/// ending in <c>EventHandler</c> isn't possible: the analyzers keep it for .NET events, CA1711.)
/// </para>
/// </summary>
public static class NotifyBuyerHandler
{
    public static Task HandleAsync(OrderPlacedEvent @event, SendNotificationHandler notifications, CancellationToken cancellationToken) =>
        notifications.HandleAsync(ToRequest(@event), cancellationToken);

    public static Task HandleAsync(PaymentFailedEvent @event, SendNotificationHandler notifications, CancellationToken cancellationToken) =>
        notifications.HandleAsync(ToRequest(@event), cancellationToken);

    public static Task HandleAsync(ShipmentDispatchedEvent @event, SendNotificationHandler notifications, CancellationToken cancellationToken) =>
        notifications.HandleAsync(ToRequest(@event), cancellationToken);

    /// <summary>
    /// The total is written with the order's own currency code ("100.50 EUR"). The <c>C</c> format
    /// would use the currency of the server's language settings instead, and a container has none.
    /// </summary>
    public static SendNotificationRequest ToRequest(OrderPlacedEvent @event)
    {
        var email = $"buyer-{@event.BuyerId:N}@placeholder.local";
        return new SendNotificationRequest(
            @event.BuyerId,
            email,
            "Order Received",
            string.Create(CultureInfo.InvariantCulture,
                $"Your order {@event.OrderId} has been received. Total: {@event.TotalAmount:N2} {@event.Currency}"),
            "Email");
    }

    /// <summary>
    /// <b>Note on user-facing copy:</b> we reflect <see cref="PaymentFailedEvent.Reason"/> into
    /// the email body. The Reason field comes from the payment gateway and is intended for
    /// internal audit; in production this should be filtered/translated to a user-friendly
    /// message rather than passing the raw provider error code through. Tracked as future
    /// product-approved copy work.
    /// </summary>
    public static SendNotificationRequest ToRequest(PaymentFailedEvent @event)
    {
        var email = $"buyer-{@event.BuyerId:N}@placeholder.local";
        var body = $"Your payment for order {@event.OrderId} could not be processed. " +
                   $"Reason: {@event.Reason}. Please update your payment method and try again.";

        return new SendNotificationRequest(
            @event.BuyerId,
            email,
            "Payment Failed",
            body,
            "Email");
    }

    public static SendNotificationRequest ToRequest(ShipmentDispatchedEvent @event)
    {
        var email = $"buyer-{@event.BuyerId:N}@placeholder.local";
        return new SendNotificationRequest(
            @event.BuyerId,
            email,
            "Order Shipped",
            $"Your order {@event.OrderId} has been shipped via {@event.Carrier}. Tracking: {@event.TrackingNumber}",
            "Email");
    }
}
