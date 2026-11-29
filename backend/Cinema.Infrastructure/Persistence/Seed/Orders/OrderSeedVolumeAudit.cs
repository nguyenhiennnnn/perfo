using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal static class OrderSeedVolumeAudit
{
    public static async Task RunAsync(
        AppDbContext db,
        ILogger logger,
        CinemaSettings settings,
        CancellationToken cancellationToken
    )
    {
        var orders = await db
            .Orders.AsNoTracking()
            .Include(o => o.Lines)
            .Include(o => o.PriceAdjustments)
            .Include(o => o.PaymentTransactions)
            .Where(o => o.OrderCode.StartsWith(OrderSeedVolume.CodePrefix))
            .ToListAsync(cancellationToken);
        var earnedOrderIds = (
            await db
                .LoyaltyPointEntries.AsNoTracking()
                .Where(e => e.Type == LoyaltyLotType.Earn && e.OrderId != null)
                .Select(e => e.OrderId!.Value)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        var violations = 0;
        foreach (var order in orders)
        {
            foreach (var message in Check(order, earnedOrderIds, settings.PointsPerAmount))
            {
                violations++;
                logger.LogWarning("Volume order {OrderCode}: {Violation}.", order.OrderCode, message);
            }
        }

        logger.LogInformation(
            "Audited {Count} volume orders, {Violations} violations.",
            orders.Count,
            violations
        );
    }

    private static IEnumerable<string> Check(
        Order order,
        HashSet<int> earnedOrderIds,
        decimal pointsPerAmount
    )
    {
        if (order.TotalAmount != OrderPricing.TotalAmount(order.Lines))
            yield return "Total differs from the sum of lines";

        if (order.DiscountAmount != order.PriceAdjustments.Sum(a => a.Amount))
            yield return "Discount differs from the sum of adjustments";

        if (order.FinalAmount != order.TotalAmount - order.DiscountAmount)
            yield return "Final differs from Total minus Discount";

        var charges = order
            .PaymentTransactions.Where(t => t.Type == PaymentTransactionType.Charge)
            .ToList();
        var collected = charges
            .Where(t => t.Status == PaymentStatus.Success)
            .Sum(t => t.Amount);
        var paid = order.Status is OrderStatus.Confirmed or OrderStatus.Cancelled;
        if (paid && collected != order.FinalAmount)
            yield return "Successful charges differ from Final";

        if (!paid && collected != 0m)
            yield return "Unpaid order has successful charges";

        foreach (var refund in order.PaymentTransactions.Where(t => t.Type == PaymentTransactionType.Refund))
        {
            var original = charges.FirstOrDefault(t =>
                t.PaymentTransactionId == refund.OriginalTransactionId
            );
            if (original is null || original.Status != PaymentStatus.Success)
                yield return "Refund does not point to a successful charge";
        }

        var refunded = order
            .PaymentTransactions.Where(t =>
                t.Type == PaymentTransactionType.Refund && t.Status != PaymentStatus.Failed
            )
            .Sum(t => t.Amount);
        if (refunded > collected)
            yield return "Refunds exceed collected amount";

        var points = LoyaltyWindow.PointsFor(
            order
                .Lines.Where(l => l.LineType is OrderLineType.Ticket or OrderLineType.Combo)
                .Sum(l => l.PaidAmount),
            pointsPerAmount
        );
        var hasEntry = earnedOrderIds.Contains(order.OrderId);
        if (order.UserId is not null && paid && points > 0 && !hasEntry)
            yield return "Paid order of a member has no loyalty entry";

        if ((!paid || order.UserId is null) && hasEntry)
            yield return "Order has a loyalty entry but should not";
    }
}
