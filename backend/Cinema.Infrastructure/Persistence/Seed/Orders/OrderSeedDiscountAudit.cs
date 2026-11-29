using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal static class OrderSeedDiscountAudit
{
    public static async Task RunAsync(
        AppDbContext db,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var orders = await db
            .Orders.AsNoTracking()
            .Include(o => o.Lines)
            .Include(o => o.PriceAdjustments)
            .ThenInclude(a => a.Allocations)
            .Include(o => o.PaymentTransactions)
            .Where(o => o.OrderCode.StartsWith(OrderSeedDiscount.CodePrefix))
            .ToListAsync(cancellationToken);
        var orderIds = orders.Select(o => o.OrderId).ToList();
        var redemptions = await db
            .PromotionRedemptions.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);
        var reservations = await db
            .BundleReservations.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => orderIds.Contains(r.OrderId))
            .ToListAsync(cancellationToken);
        var bundles = await db
            .Bundles.IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(b => b.BundleId, cancellationToken);

        var violations = 0;
        void Report(string code, string message)
        {
            violations++;
            logger.LogWarning("Discount order {OrderCode}: {Violation}.", code, message);
        }

        foreach (var order in orders)
        {
            foreach (var message in CheckOrder(order))
                Report(order.OrderCode, message);

            foreach (
                var message in CheckHolds(
                    order,
                    redemptions.Where(r => r.OrderId == order.OrderId).ToList(),
                    reservations.Where(r => r.OrderId == order.OrderId).ToList(),
                    bundles
                )
            )
                Report(order.OrderCode, message);
        }

        foreach (var message in await CheckCountersAsync(db, bundles, cancellationToken))
        {
            violations++;
            logger.LogWarning("Discount counters: {Violation}.", message);
        }

        logger.LogInformation(
            "Audited {Count} discount orders, {Violations} violations.",
            orders.Count,
            violations
        );
    }

    private static IEnumerable<string> CheckOrder(Order order)
    {
        if (order.TotalAmount != OrderPricing.TotalAmount(order.Lines))
            yield return "Total differs from the sum of lines";

        if (order.DiscountAmount != order.PriceAdjustments.Sum(a => a.Amount))
            yield return "Discount differs from the sum of adjustments";

        if (order.FinalAmount != order.TotalAmount - order.DiscountAmount)
            yield return "Final differs from Total minus Discount";

        if (order.PriceAdjustments.Count == 0)
            yield return "Order has no price adjustment";

        foreach (var adjustment in order.PriceAdjustments)
        {
            if (adjustment.Amount != adjustment.Allocations.Sum(a => a.Amount))
                yield return $"Adjustment {adjustment.Type} differs from its allocations";

            if (adjustment.Allocations.Any(a => order.Lines.All(l => l.OrderLineId != a.OrderLineId)))
                yield return $"Adjustment {adjustment.Type} allocates to a foreign line";
        }

        var allocated = order
            .PriceAdjustments.SelectMany(a => a.Allocations)
            .GroupBy(a => a.OrderLineId)
            .ToDictionary(g => g.Key, g => g.Sum(a => a.Amount));
        foreach (var line in order.Lines)
        {
            var expected =
                line.LockedUnitPrice * line.Quantity - allocated.GetValueOrDefault(line.OrderLineId);
            if (line.PaidAmount != expected)
                yield return "Line paid amount differs from price minus allocations";
        }

        var charges = order
            .PaymentTransactions.Where(t => t.Type == PaymentTransactionType.Charge)
            .ToList();
        var collected = charges.Where(t => t.Status == PaymentStatus.Success).Sum(t => t.Amount);
        var paid = order.Status is OrderStatus.Confirmed or OrderStatus.Cancelled;
        if (paid && collected != order.FinalAmount)
            yield return "Successful charges differ from Final";

        if (!paid && collected != 0m)
            yield return "Unpaid order has successful charges";

        foreach (
            var refund in order.PaymentTransactions.Where(t =>
                t.Type == PaymentTransactionType.Refund
            )
        )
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

        var lineRefunds = order.Lines.Sum(l => l.RefundedAmount);
        if (lineRefunds > refunded)
            yield return "Line refunds exceed refund transactions";
    }

    private static IEnumerable<string> CheckHolds(
        Order order,
        IReadOnlyList<PromotionRedemption> redemptions,
        IReadOnlyList<BundleReservation> reservations,
        IReadOnlyDictionary<int, Bundle> bundles
    )
    {
        var expectedRedemption = order.Status switch
        {
            OrderStatus.Pending => PromotionRedemptionStatus.Reserved,
            OrderStatus.Expired => PromotionRedemptionStatus.Released,
            _ => PromotionRedemptionStatus.Redeemed,
        };
        var expectedReservation = order.Status switch
        {
            OrderStatus.Pending => ResourceHoldStatus.Reserved,
            OrderStatus.Expired => ResourceHoldStatus.Released,
            _ => ResourceHoldStatus.Committed,
        };

        var promotionAdjustments = order
            .PriceAdjustments.Where(a =>
                a.Type == PriceAdjustmentType.Promotion && a.Amount > 0m
            )
            .ToList();
        if (redemptions.Count != promotionAdjustments.Count)
            yield return "Redemption count differs from promotion adjustments";

        foreach (var adjustment in promotionAdjustments)
        {
            var redemption = redemptions.FirstOrDefault(r => r.PromotionId == adjustment.ReferenceId);
            if (redemption is null)
            {
                yield return "Promotion adjustment has no redemption";
                continue;
            }

            if (redemption.DiscountAmount != adjustment.Amount)
                yield return "Redemption amount differs from promotion adjustment";
            if (redemption.Status != expectedRedemption)
                yield return $"Redemption status {redemption.Status} does not fit order {order.Status}";
            if (redemption.UserId != order.UserId)
                yield return "Redemption user differs from order user";
        }

        var packageGroups = order
            .PriceAdjustments.Where(a =>
                a.Type == PriceAdjustmentType.PackagePrice && a.ReferenceId != null
            )
            .GroupBy(a => a.ReferenceId!.Value)
            .ToList();
        var limited = packageGroups
            .Where(g => bundles.TryGetValue(g.Key, out var bundle) && bundle.DailyLimit != null)
            .ToList();
        if (reservations.Count != limited.Count)
            yield return "Reservation count differs from limited bundles";

        foreach (var group in limited)
        {
            var reservation = reservations.FirstOrDefault(r => r.BundleId == group.Key);
            if (reservation is null)
            {
                yield return "Limited bundle has no reservation";
                continue;
            }

            if (reservation.Quantity != group.Count())
                yield return "Reservation quantity differs from bundle adjustments";
            if (reservation.Status != expectedReservation)
                yield return $"Reservation status {reservation.Status} does not fit order {order.Status}";
        }
    }

    private static async Task<List<string>> CheckCountersAsync(
        AppDbContext db,
        IReadOnlyDictionary<int, Bundle> bundles,
        CancellationToken cancellationToken
    )
    {
        var messages = new List<string>();

        var effective = (
            await db
                .PromotionRedemptions.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(r => r.Status != PromotionRedemptionStatus.Released)
                .Select(r => new
                {
                    r.PromotionId,
                    r.UserId,
                    r.DiscountAmount,
                })
                .ToListAsync(cancellationToken)
        )
            .ToList();
        var promotions = await db
            .Promotions.IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (var promotion in promotions)
        {
            var rows = effective.Where(r => r.PromotionId == promotion.PromotionId).ToList();
            if (promotion.ConsumedCount != rows.Count)
                messages.Add($"Promotion {promotion.Code} ConsumedCount differs from redemptions");
            if (promotion.ConsumedBudget != rows.Sum(r => r.DiscountAmount))
                messages.Add($"Promotion {promotion.Code} ConsumedBudget differs from redemptions");
            if (promotion.TotalUsageLimit is { } limit && rows.Count > limit)
                messages.Add($"Promotion {promotion.Code} exceeds TotalUsageLimit");
            if (promotion.BudgetAmount is { } budget && promotion.ConsumedBudget > budget)
                messages.Add($"Promotion {promotion.Code} exceeds BudgetAmount");
            if (
                promotion.PerCustomerLimit is { } perCustomer
                && rows
                    .Where(r => r.UserId != null)
                    .GroupBy(r => r.UserId)
                    .Any(g => g.Count() > perCustomer)
            )
                messages.Add($"Promotion {promotion.Code} exceeds PerCustomerLimit");
        }

        var usages = await db
            .PromotionCustomerUsages.IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (var usage in usages)
        {
            var count = effective.Count(r =>
                r.PromotionId == usage.PromotionId && r.UserId == usage.UserId
            );
            if (usage.ConsumedCount != count)
                messages.Add(
                    $"PromotionCustomerUsage {usage.PromotionId}/{usage.UserId} differs from redemptions"
                );
        }

        var reservations = await db
            .BundleReservations.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Status != ResourceHoldStatus.Released)
            .ToListAsync(cancellationToken);
        var daily = await db
            .BundleDailyUsages.IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (var usage in daily)
        {
            var used = reservations
                .Where(r => r.BundleId == usage.BundleId && r.BusinessDate == usage.BusinessDate)
                .Sum(r => r.Quantity);
            if (usage.UsedCount != used)
                messages.Add(
                    $"BundleDailyUsage {usage.BundleId}/{usage.BusinessDate} differs from reservations"
                );
            if (
                bundles.TryGetValue(usage.BundleId, out var bundle)
                && bundle.DailyLimit is { } limit
                && usage.UsedCount > limit
            )
                messages.Add($"Bundle {bundle.Name} exceeds DailyLimit on {usage.BusinessDate}");
        }

        var known = daily.Select(u => (u.BundleId, u.BusinessDate)).ToHashSet();
        foreach (var key in reservations.Select(r => (r.BundleId, r.BusinessDate)).Distinct())
        {
            if (!known.Contains(key))
                messages.Add($"BundleDailyUsage {key.BundleId}/{key.BusinessDate} is missing");
        }

        return messages;
    }
}
