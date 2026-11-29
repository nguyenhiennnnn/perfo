using Cinema.Application.Caching;
using Cinema.Application.Utils;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OrderDiscountSeedGroup : ISeedGroup
{
    public string Name => "orders-discount";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(
            context,
            cancellationToken,
            ShowtimeScheduler.HistoryDays
        );
        if (c is null)
            return;

        if (
            await c.Db.Orders.AnyAsync(
                o => o.OrderCode.StartsWith(OrderSeedDiscount.CodePrefix),
                cancellationToken
            )
        )
            return;

        var buyers = await OrderVolumeSeedGroup.LoadBuyersAsync(c);
        var staff = c.Staff.Values.ToList();
        var combos = c.Combos.Values.ToList();
        var showtimes = await LoadShowtimesAsync(c);
        if (buyers.Count == 0 || staff.Count == 0 || showtimes.Count == 0)
        {
            c.Logger.LogWarning(
                "Skip seeding discount orders: missing buyers, staff or showtimes."
            );
            return;
        }

        var promotions = (
            await c
                .Db.Promotions.AsNoTracking()
                .Where(p => p.IsActive && !p.IsDeleted)
                .ToListAsync(cancellationToken)
        )
            .Select(p => PromotionSnapshot.From(p))
            .ToList();
        var bundles = (
            await c
                .Db.Bundles.AsNoTracking()
                .Include(b => b.Items)
                .Where(b => b.IsActive && !b.IsDeleted)
                .ToListAsync(cancellationToken)
        )
            .Select(b => BundleSnapshot.From(b))
            .ToList();
        if (promotions.Count == 0 && bundles.Count == 0)
        {
            c.Logger.LogWarning("Skip seeding discount orders: no promotions or bundles.");
            return;
        }

        var ticketTypes = (
            await c
                .Db.TicketTypes.AsNoTracking()
                .Where(t => t.IsActive && !t.IsDeleted)
                .ToListAsync(cancellationToken)
        )
            .Select(t => TicketTypeSnapshot.From(t))
            .ToDictionary(t => t.TicketTypeId);
        var firstPurchaseAt = (
            await c
                .Db.Orders.AsNoTracking()
                .Where(o =>
                    o.UserId != null
                    && o.Status == OrderStatus.Confirmed
                    && (o.Type == OrderType.Ticket || o.Type == OrderType.Combo)
                )
                .GroupBy(o => o.UserId!.Value)
                .Select(g => new { UserId = g.Key, At = g.Min(o => o.CreatedAt) })
                .ToListAsync(cancellationToken)
        ).ToDictionary(x => x.UserId, x => x.At);

        var run = new OrderSeedDiscountRun(
            c,
            new Random(OrderSeedDiscount.RandomSeed),
            buyers,
            staff,
            combos,
            showtimes,
            promotions,
            bundles,
            ticketTypes,
            firstPurchaseAt
        );
        var plans = run.BuildPlans(OrderSeedDiscount.PlanCount);
        var seeded = 0;
        foreach (var plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await run.SeedAsync(plan, seeded + 1))
                seeded++;
        }

        c.Logger.LogInformation(
            "Seeded {Count}/{Total} discount orders.",
            seeded,
            plans.Count
        );
        if (seeded == 0)
            return;

        c.Db.ChangeTracker.Clear();
        var views = run.BuildViews();
        c.Db.BundleViews.AddRange(views);
        await c.Db.SaveChangesAsync(cancellationToken);
        c.Db.ChangeTracker.Clear();
        c.Logger.LogInformation("Seeded {Count} bundle views.", views.Count);

        await OrderSeedDiscountReconciler.RunAsync(c.Db, c.Logger, cancellationToken);
        await OrderSeedDiscountAudit.RunAsync(c.Db, c.Logger, cancellationToken);
    }

    private static async Task<List<DiscountShowtime>> LoadShowtimesAsync(OrderSeedContext c)
    {
        var seeds = OrderVolumeSeedGroup.SelectShowtimes(c);
        var ids = seeds.Select(s => s.ShowtimeId).ToList();
        var meta = (
            await c
                .Db.Showtimes.AsNoTracking()
                .Where(s => ids.Contains(s.ShowtimeId) && s.Kind != ShowtimeKind.Private)
                .Select(s => new
                {
                    s.ShowtimeId,
                    s.MovieId,
                    AgeRatingId = s.Movie.AgeRatingId,
                    s.Room.ScreenTypeId,
                    s.Kind,
                })
                .ToListAsync(c.Token)
        ).ToDictionary(x => x.ShowtimeId);

        return
        [
            .. seeds
                .Where(s => meta.ContainsKey(s.ShowtimeId))
                .Select(s =>
                {
                    var m = meta[s.ShowtimeId];
                    return new DiscountShowtime(
                        s,
                        m.MovieId,
                        m.AgeRatingId,
                        m.ScreenTypeId,
                        m.Kind,
                        BusinessDay.Of(
                            s.StartTime,
                            c.Settings.OpeningTime,
                            c.Settings.ClosingTime
                        )
                    );
                }),
        ];
    }
}
