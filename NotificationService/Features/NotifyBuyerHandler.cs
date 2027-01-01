using NextAurora.Contracts.Events;

namespace NotificationService.Features;

/// <summary>
/// Three event handlers in one class. Each <c>Handle</c> overload converts a domain event from
/// another service into a <see cref="SendNotificationRequest"/>; Wolverine sees the returned
/// command and cascades it to <see cref="SendNotificationHandler"/>.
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
    public static SendNotificationRequest Handle(OrderPlacedEvent @event)
    {
        var email = $"buyer-{@event.BuyerId:N}@placeholder.local";
        return new SendNotificationRequest(
            @event.BuyerId,
            email,
            "Order Received",
            $"Your order {@event.OrderId} has been received. Total: {@event.TotalAmount:C}",
            "Email");
    }

    /// <summary>
    /// <b>Note on user-facing copy:</b> we reflect <see cref="PaymentFailedEvent.Reason"/> into
    /// the email body. The Reason field comes from the payment gateway and is intended for
    /// internal audit; in production this should be filtered/translated to a user-friendly
    /// message rather than passing the raw provider error code through. Tracked as future
    /// product-approved copy work.
    /// </summary>
    public static SendNotificationRequest Handle(PaymentFailedEvent @event)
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

    public static SendNotificationRequest Handle(ShipmentDispatchedEvent @event)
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
