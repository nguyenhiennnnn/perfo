using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal static class OrderSeedDiscountReconciler
{
    public static async Task RunAsync(
        AppDbContext db,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var promotions = await ReconcilePromotionsAsync(db, cancellationToken);
        var customers = await ReconcileCustomerUsagesAsync(db, cancellationToken);
        var bundles = await ReconcileBundleUsagesAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        logger.LogInformation(
            "Reconciled usage counters: {Promotions} promotions, {Customers} customer usages, {Bundles} bundle daily usages.",
            promotions,
            customers,
            bundles
        );
    }

    private static async Task<int> ReconcilePromotionsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var effective = (
            await db
                .PromotionRedemptions.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(r => r.Status != PromotionRedemptionStatus.Released)
                .Select(r => new { r.PromotionId, r.DiscountAmount })
                .ToListAsync(cancellationToken)
        )
            .GroupBy(r => r.PromotionId)
            .ToDictionary(g => g.Key, g => (Count: g.Count(), Amount: g.Sum(r => r.DiscountAmount)));

        var promotions = await db.Promotions.IgnoreQueryFilters().ToListAsync(cancellationToken);
        foreach (var promotion in promotions)
        {
            var total = effective.GetValueOrDefault(promotion.PromotionId);
            promotion.ConsumedCount = total.Count;
            promotion.ConsumedBudget = total.Amount;
        }

        return promotions.Count;
    }

    private static async Task<int> ReconcileCustomerUsagesAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .PromotionRedemptions.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.UserId != null)
            .Select(r => new
            {
                r.PromotionId,
                UserId = r.UserId!.Value,
                r.Status,
            })
            .ToListAsync(cancellationToken);
        var effective = rows
            .GroupBy(r => (r.PromotionId, r.UserId))
            .ToDictionary(g => g.Key, g => g.Count(r => r.Status != PromotionRedemptionStatus.Released));

        var usages = await db
            .PromotionCustomerUsages.IgnoreQueryFilters()
            .ToListAsync(cancellationToken);
        var known = usages.ToDictionary(u => (u.PromotionId, u.UserId));
        foreach (var usage in usages)
            usage.ConsumedCount = effective.GetValueOrDefault((usage.PromotionId, usage.UserId));

        foreach (var (key, count) in effective)
        {
            if (known.ContainsKey(key))
                continue;

            db.PromotionCustomerUsages.Add(
                new PromotionCustomerUsage
                {
                    PromotionId = key.PromotionId,
                    UserId = key.UserId,
                    ConsumedCount = count,
                }
            );
        }

        return effective.Count;
    }

    private static async Task<int> ReconcileBundleUsagesAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .BundleReservations.IgnoreQueryFilters()
            .AsNoTracking()
            .Select(r => new
            {
                r.BundleId,
                r.BusinessDate,
                r.Quantity,
                r.Status,
            })
            .ToListAsync(cancellationToken);
        var effective = rows
            .GroupBy(r => (r.BundleId, r.BusinessDate))
            .ToDictionary(
                g => g.Key,
                g => g.Where(r => r.Status != ResourceHoldStatus.Released).Sum(r => r.Quantity)
            );

        var usages = await db.BundleDailyUsages.IgnoreQueryFilters().ToListAsync(cancellationToken);
        var known = usages.ToDictionary(u => (u.BundleId, u.BusinessDate));
        foreach (var usage in usages)
            usage.UsedCount = effective.GetValueOrDefault((usage.BundleId, usage.BusinessDate));

        foreach (var (key, used) in effective)
        {
            if (known.ContainsKey(key))
                continue;

            db.BundleDailyUsages.Add(
                new BundleDailyUsage
                {
                    BundleId = key.BundleId,
                    BusinessDate = key.BusinessDate,
                    UsedCount = used,
                }
            );
        }

        return effective.Count;
    }
}
