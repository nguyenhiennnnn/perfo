using Cinema.Application.Services.SalesStats;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ShowtimeOperationsSeedGroup : ISeedGroup
{
    private const int PaceBatchSize = 1000;

    private sealed record BlockSpec(
        string ScreenType,
        int RoomOrdinal,
        int FromDay,
        int ToDay,
        SeatBlockType Type,
        string Reason,
        (string Row, int Number)[] Seats,
        bool Expires
    );

    private static readonly BlockSpec[] BlockSpecs =
    [
        new(
            RoomCatalogSeedGroup.ScreenType2D,
            1,
            0,
            10,
            SeatBlockType.Broken,
            "Ghế B4 kẹt cơ cấu ngả lưng, chờ kỹ thuật thay thế",
            [("B", 4)],
            true
        ),
        new(
            RoomCatalogSeedGroup.ScreenTypeImax,
            0,
            0,
            ShowtimeScheduler.FutureDays,
            SeatBlockType.Broken,
            "Ghế VIP G9 hỏng bộ rung âm trầm, đã báo kỹ thuật",
            [("G", 9)],
            false
        ),
        new(
            RoomCatalogSeedGroup.ScreenType3D,
            0,
            5,
            5,
            SeatBlockType.Maintenance,
            "Kiểm tra hệ thống điện sàn khu vực hàng A",
            [("A", 4), ("A", 5), ("A", 6)],
            true
        ),
        new(
            RoomCatalogSeedGroup.ScreenType2D,
            0,
            2,
            4,
            SeatBlockType.Maintenance,
            "Thay đệm ghế đôi H5-H6",
            [("H", 5), ("H", 6)],
            true
        ),
    ];

    public string Name => "showtime-operations";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;

        var blocks = await SeedSeatBlocksAsync(db, now, cancellationToken);
        var paces = await SeedSalesPacesAsync(db, now, cancellationToken);

        if (blocks > 0 || paces > 0)
            context.Logger.LogInformation(
                "Seeded {Blocks} seat blocks and {Paces} showtime sales paces.",
                blocks,
                paces
            );
    }

    private static async Task<int> SeedSeatBlocksAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var rooms = await db
            .CinemaRooms.AsNoTracking()
            .Include(r => r.ScreenType)
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomId)
            .ToListAsync(cancellationToken);
        var adminUserId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var today = ShowtimeScheduler.LocalDay(now);

        var total = 0;
        foreach (var spec in BlockSpecs)
        {
            var room = rooms
                .Where(r => r.ScreenType?.Name == spec.ScreenType)
                .Skip(spec.RoomOrdinal)
                .FirstOrDefault();
            if (room is null)
                continue;

            var applied = await db.SeatBlocks.AnyAsync(
                b => b.Reason == spec.Reason && b.Showtime.RoomId == room.RoomId,
                cancellationToken
            );
            if (applied)
                continue;

            var windowStart = BusinessTime.StartOfDayUtc(today.AddDays(spec.FromDay));
            var from = windowStart > now ? windowStart : now;
            var to = BusinessTime.StartOfNextDayUtc(today.AddDays(spec.ToDay));
            var expiresAt = spec.Expires ? to : (DateTime?)null;
            var rows = spec.Seats.Select(s => s.Row).Distinct().ToList();
            var numbers = spec.Seats.Select(s => s.Number).Distinct().ToList();

            var candidates = await db
                .ShowtimeSeats.Include(ss => ss.Seat)
                .Where(ss =>
                    ss.Showtime.RoomId == room.RoomId
                    && ss.Showtime.Status == ShowtimeStatus.Scheduled
                    && ss.Showtime.StartTime > from
                    && ss.Showtime.StartTime < to
                    && ss.Status == ShowtimeSeatStatus.Available
                    && rows.Contains(ss.Seat.SeatRow)
                    && numbers.Contains(ss.Seat.SeatNumber)
                    && !ss.OrderLines.Any()
                    && !db.SeatBlocks.Any(b => b.ShowtimeSeatId == ss.ShowtimeSeatId)
                )
                .ToListAsync(cancellationToken);

            var chosen = candidates
                .Where(c =>
                    spec.Seats.Any(s => s.Row == c.Seat.SeatRow && s.Number == c.Seat.SeatNumber)
                )
                .GroupBy(c => c.ShowtimeId)
                .Where(g => g.Count() == spec.Seats.Length)
                .SelectMany(g => g)
                .ToList();
            if (chosen.Count == 0)
                continue;

            foreach (var seat in chosen)
            {
                seat.Status = ShowtimeSeatStatus.Blocked;
                db.SeatBlocks.Add(
                    new SeatBlock
                    {
                        ShowtimeId = seat.ShowtimeId,
                        ShowtimeSeat = seat,
                        Type = spec.Type,
                        Reason = spec.Reason,
                        ExpiresAt = expiresAt,
                        CreatedByUserId = adminUserId,
                        CreatedAt = now.AddDays(-1),
                    }
                );
            }

            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            total += chosen.Count;
        }

        return total;
    }

    private static async Task<int> SeedSalesPacesAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var customMark =
            await db
                .CinemaSettings.AsNoTracking()
                .Select(s => (int?)s.SalesPaceCustomMarkMinutes)
                .FirstOrDefaultAsync(cancellationToken)
            ?? CinemaSettings.DefaultSalesPaceCustomMarkMinutes;
        var marks = SalesStatsMarks.For(customMark);
        var horizon = now.AddMinutes(SalesStatsMarks.LookaheadMinutes(customMark));

        var showtimes = await db
            .Showtimes.AsNoTracking()
            .Where(s => s.StartTime <= horizon)
            .Select(s => new { s.ShowtimeId, s.StartTime })
            .ToListAsync(cancellationToken);
        if (showtimes.Count == 0)
            return 0;

        var existing = (
            await db
                .ShowtimeSalesPaces.AsNoTracking()
                .Select(p => new { p.ShowtimeId, p.MarkMinutesBeforeStart })
                .ToListAsync(cancellationToken)
        )
            .Select(p => (p.ShowtimeId, p.MarkMinutesBeforeStart))
            .ToHashSet();

        var sellable = await db
            .ShowtimeSeats.AsNoTracking()
            .WhereSellable()
            .Where(ss => ss.Showtime.StartTime <= horizon)
            .GroupBy(ss => ss.ShowtimeId)
            .Select(g => new { ShowtimeId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ShowtimeId, x => x.Count, cancellationToken);

        var lines = (
            await db
                .OrderLines.AsNoTracking()
                .Where(l =>
                    l.LineType == OrderLineType.Ticket
                    && l.ShowtimeId != null
                    && !db.OrderExchanges.Any(e => e.OldOrderLineId == l.OrderLineId)
                    && (
                        l.Order.Status == OrderStatus.Confirmed
                        || (
                            l.Order.Status == OrderStatus.Cancelled
                            && l.Order.PaymentTransactions.Any(t =>
                                t.Type == PaymentTransactionType.Charge
                                && t.Status == PaymentStatus.Success
                            )
                        )
                    )
                )
                .Select(l => new
                {
                    ShowtimeId = l.ShowtimeId!.Value,
                    l.Quantity,
                    OrderStatus = l.Order.Status,
                    OrderCreatedAt = l.Order.CreatedAt,
                    l.Order.CancelledAt,
                    FirstPaidAt = l
                        .Order.PaymentTransactions.Where(t =>
                            t.Type == PaymentTransactionType.Charge
                            && t.Status == PaymentStatus.Success
                            && t.CompletedAt != null
                        )
                        .Min(t => t.CompletedAt),
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(l => l.ShowtimeId);

        var paces = new List<ShowtimeSalesPace>();
        foreach (var showtime in showtimes)
        {
            var seats = sellable.GetValueOrDefault(showtime.ShowtimeId);
            foreach (var mark in marks)
            {
                var markTime = showtime.StartTime.AddMinutes(-mark);
                if (now < markTime || existing.Contains((showtime.ShowtimeId, mark)))
                    continue;

                var sold = lines[showtime.ShowtimeId]
                    .Where(l =>
                        (l.FirstPaidAt ?? l.OrderCreatedAt) <= markTime
                        && (
                            l.OrderStatus == OrderStatus.Confirmed
                            || (l.CancelledAt is { } cancelledAt && cancelledAt > markTime)
                        )
                    )
                    .Sum(l => l.Quantity);
                var percent =
                    seats > 0
                        ? Math.Min(
                            100m,
                            Math.Round(sold * 100m / seats, 2, MidpointRounding.AwayFromZero)
                        )
                        : 0m;

                paces.Add(
                    new ShowtimeSalesPace
                    {
                        ShowtimeId = showtime.ShowtimeId,
                        MarkMinutesBeforeStart = mark,
                        TicketsSold = sold,
                        SellableSeats = seats,
                        SoldPercent = percent,
                        UpdatedAt = now,
                    }
                );
            }
        }

        foreach (var batch in paces.Chunk(PaceBatchSize))
        {
            db.ShowtimeSalesPaces.AddRange(batch);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        return paces.Count;
    }
}
