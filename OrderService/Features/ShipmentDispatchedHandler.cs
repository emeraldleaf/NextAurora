using Microsoft.EntityFrameworkCore;
using NextAurora.Contracts.Events;
using OrderService.Domain;
using OrderService.Infrastructure.Data;

namespace OrderService.Features;

/// <summary>
/// Reacts to <see cref="ShipmentDispatchedEvent"/> — transitions <c>Paid → Shipped</c>. Same
/// idempotency pattern as <see cref="PaymentCompletedHandler"/>: load, status-guard, mutate,
/// save.
///
/// <para>
/// <b>This event can come too early.</b> Payment tells Order and Shipping at the same time, through
/// two queues. When Order's copy has to be tried again, Shipping is done first and the order is
/// still <c>Placed</c>. The guard lets that case through on purpose: <c>MarkAsShipped</c> refuses
/// it, and the retry rule (<c>AddTransientFailureRetry</c>) brings the event back once the payment
/// is in. Returning early instead would drop it, and the order would stay <c>Paid</c> for good.
/// </para>
/// </summary>
public class ShipmentDispatchedHandler(OrderDbContext context)
{
    public async Task HandleAsync(ShipmentDispatchedEvent @event, CancellationToken cancellationToken)
    {
        var order = await context.Orders.FirstOrDefaultAsync(o => o.Id == @event.OrderId, cancellationToken);
        if (order is null) return;

        // Already shipped, or cancelled or refused: nothing left to do. Placed is not in this list;
        // see "This event can come too early" above.
        if (order.Status is not (OrderStatus.Placed or OrderStatus.Paid)) return;

        order.MarkAsShipped();
        await context.SaveChangesAsync(cancellationToken);
    }
}
