using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence.Seed.Groups;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Infrastructure.Persistence.Seed;

internal static class ShowtimeClosureSeeder
{
    private sealed record ClosureSpec(
        string ScreenType,
        int RoomOrdinal,
        string Reason,
        Func<DateOnly, DateTime, (DateTime Start, DateTime End)> Window
    );

    private static readonly ClosureSpec[] Specs =
    [
        new(
            RoomCatalogSeedGroup.ScreenTypeImax,
            0,
            "Nâng cấp hệ thống âm thanh phòng IMAX",
            (today, _) => WholeDays(today, -34, -32)
        ),
        new(
            RoomCatalogSeedGroup.ScreenType2D,
            1,
            "Thay ghế hỏng và vệ sinh sâu khu vực ghế VIP",
            (today, _) => WholeDays(today, -18, -18)
        ),
        new(
            RoomCatalogSeedGroup.ScreenType3D,
            0,
            "Sửa chữa máy chiếu 3D đột xuất",
            (_, now) =>
            {
                var minute = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, now.Kind);
                return (minute.AddHours(-2), minute.AddHours(5));
            }
        ),
        new(
            RoomCatalogSeedGroup.ScreenType2D,
            0,
            "Bảo trì hệ thống điều hòa phòng chiếu",
            (today, _) =>
                (
                    BusinessTime.ToUtc(today.AddDays(12), new TimeOnly(8, 0)),
                    BusinessTime.ToUtc(today.AddDays(12), new TimeOnly(14, 0))
                )
        ),
        new(
            RoomCatalogSeedGroup.ScreenTypeImax,
            0,
            "Bảo trì máy chiếu laser IMAX định kỳ",
            (today, _) => WholeDays(today, 16, 17)
        ),
    ];

    public static async Task<int> SeedAsync(
        AppDbContext db,
        ShowtimePlan plan,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var existing = (
            await db
                .RoomClosures.AsNoTracking()
                .Select(c => new { c.RoomId, c.Reason })
                .ToListAsync(cancellationToken)
        )
            .Select(c => (c.RoomId, c.Reason))
            .ToHashSet();
        var adminUserId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var today = ShowtimeScheduler.LocalDay(now);

        var created = new List<RoomClosure>();
        foreach (var spec in Specs)
        {
            var room = plan
                .Rooms.Where(r => r.ScreenType?.Name == spec.ScreenType)
                .Skip(spec.RoomOrdinal)
                .FirstOrDefault();
            if (room is null || existing.Contains((room.RoomId, spec.Reason)))
                continue;

            var (start, end) = spec.Window(today, now);
            var createdAt = start.AddDays(-3) < now ? start.AddDays(-3) : now.AddDays(-1);
            created.Add(
                new RoomClosure
                {
                    RoomId = room.RoomId,
                    StartTime = start,
                    EndTime = end,
                    Reason = spec.Reason,
                    CreatedByUserId = adminUserId,
                    CreatedAt = createdAt,
                }
            );
            plan.Closed.Add(new ShowtimeSlot(room.RoomId, start, end));
        }

        if (created.Count == 0)
            return 0;

        db.RoomClosures.AddRange(created);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return created.Count;
    }

    private static (DateTime Start, DateTime End) WholeDays(DateOnly today, int from, int to) =>
        (
            BusinessTime.StartOfDayUtc(today.AddDays(from)),
            BusinessTime.StartOfNextDayUtc(today.AddDays(to))
        );
}
