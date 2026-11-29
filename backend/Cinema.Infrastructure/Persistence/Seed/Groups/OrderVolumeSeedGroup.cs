using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OrderVolumeSeedGroup : ISeedGroup
{
    public string Name => "orders-volume";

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
                o => o.OrderCode.StartsWith(OrderSeedVolume.CodePrefix),
                cancellationToken
            )
        )
            return;

        var buyers = await LoadBuyersAsync(c);
        var staff = c.Staff.Values.ToList();
        var combos = c.Combos.Values.ToList();
        var showtimes = SelectShowtimes(c);
        if (buyers.Count == 0 || staff.Count == 0 || showtimes.Count == 0)
        {
            c.Logger.LogWarning("Skip seeding volume orders: missing buyers, staff or showtimes.");
            return;
        }

        var run = new OrderSeedVolumeRun(
            c,
            new Random(OrderSeedVolume.RandomSeed),
            buyers,
            staff,
            combos,
            showtimes
        );
        var seeded = 0;
        for (var sequence = 1; sequence <= OrderSeedVolume.OrderCount; sequence++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await run.SeedOrderAsync(sequence))
                seeded++;
        }

        c.Logger.LogInformation(
            "Seeded {Count}/{Total} volume orders.",
            seeded,
            OrderSeedVolume.OrderCount
        );
    }

    internal static async Task<List<SeedBuyer>> LoadBuyersAsync(OrderSeedContext c)
    {
        var profileUserIds = await c
            .Db.CustomerProfiles.AsNoTracking()
            .Select(p => p.UserId)
            .ToListAsync(c.Token);
        return await c
            .Db.Users.AsNoTracking()
            .Where(u =>
                u.RoleId == SeedUsers.CustomerRoleId
                && u.IsActive
                && u.EmailConfirmed
                && profileUserIds.Contains(u.UserId)
            )
            .OrderBy(u => u.UserId)
            .Select(u => new SeedBuyer(u.UserId, u.FullName, u.Phone))
            .ToListAsync(c.Token);
    }

    internal static List<SeedShowtime> SelectShowtimes(OrderSeedContext c)
    {
        var endedBefore = c.Now.AddMinutes(-5);
        var leadCutoff = c.Now.AddHours(c.Settings.CancelDeadlineHours + 1);
        return
        [
            .. c.Pool.Rows.Where(s =>
                s.Status != ShowtimeStatus.Cancelled
                && (
                    s.EndTime < endedBefore
                    || (s.Status == ShowtimeStatus.Scheduled && s.StartTime > leadCutoff)
                )
            ),
        ];
    }
}
