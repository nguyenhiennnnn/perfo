using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OrderVolumeSeatHoldSeedGroup : ISeedGroup
{
    public string Name => "orders-volume-seat-holds";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var orders = await db
            .Orders.AsNoTracking()
            .Include(o => o.Lines.Where(l => l.LineType == OrderLineType.Ticket))
            .ThenInclude(l => l.ShowtimeSeat)
            .Where(o =>
                o.OrderCode.StartsWith(OrderSeedVolume.CodePrefix) && o.Type == OrderType.Ticket
            )
            .OrderBy(o => o.OrderId)
            .ToListAsync(cancellationToken);
        if (orders.Count == 0)
            return;

        if (await AlreadySeededAsync(db, orders[0], cancellationToken))
            return;

        var settings =
            await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
            ?? new CinemaSettings();
        var showtimeIds = orders
            .SelectMany(o => o.Lines)
            .Where(l => l.ShowtimeSeat is not null)
            .Select(l => l.ShowtimeSeat!.ShowtimeId)
            .Distinct()
            .ToList();
        var showtimes = await db
            .Showtimes.AsNoTracking()
            .Where(s => showtimeIds.Contains(s.ShowtimeId))
            .Select(s => new
            {
                s.ShowtimeId,
                s.RoomId,
                s.MovieId,
                s.StartTime,
            })
            .ToDictionaryAsync(s => s.ShowtimeId, cancellationToken);

        var events = new List<SeatHoldEvent>();
        foreach (var order in orders)
        {
            foreach (var seat in order.Lines.Select(l => l.ShowtimeSeat).OfType<ShowtimeSeat>())
            {
                if (!showtimes.TryGetValue(seat.ShowtimeId, out var showtime))
                    continue;

                var businessDate = BusinessDay.Of(
                    showtime.StartTime,
                    settings.OpeningTime,
                    settings.ClosingTime
                );
                events.Add(NewEvent(seat, showtime.RoomId, showtime.MovieId, businessDate, SeatHoldEventType.Held, order.CreatedAt));

                var closing = ClosingEvent(order);
                if (closing is { } close)
                    events.Add(NewEvent(seat, showtime.RoomId, showtime.MovieId, businessDate, close.Type, close.At));
            }
        }

        db.SeatHoldEvents.AddRange(events);
        await db.SaveChangesAsync(cancellationToken);
        context.Logger.LogInformation("Seeded {Count} volume seat hold events.", events.Count);

        await OrderSeedVolumeAudit.RunAsync(db, context.Logger, settings, cancellationToken);
    }

    private static (SeatHoldEventType Type, DateTime At)? ClosingEvent(Order order) =>
        order.Status switch
        {
            OrderStatus.Expired when order.ExpiresAt is { } expiresAt => (
                SeatHoldEventType.Expired,
                expiresAt
            ),
            OrderStatus.Cancelled when order.CancelledAt is { } cancelledAt => (
                SeatHoldEventType.Released,
                cancelledAt
            ),
            _ => null,
        };

    private static SeatHoldEvent NewEvent(
        ShowtimeSeat seat,
        int roomId,
        int movieId,
        DateOnly businessDate,
        SeatHoldEventType type,
        DateTime occurredAt
    ) =>
        new()
        {
            ShowtimeId = seat.ShowtimeId,
            SeatId = seat.SeatId,
            RoomId = roomId,
            MovieId = movieId,
            BusinessDate = businessDate,
            Type = type,
            OccurredAt = occurredAt,
        };

    private static async Task<bool> AlreadySeededAsync(
        AppDbContext db,
        Order first,
        CancellationToken cancellationToken
    )
    {
        var seat = first.Lines.Select(l => l.ShowtimeSeat).OfType<ShowtimeSeat>().FirstOrDefault();
        if (seat is null)
            return false;

        return await db.SeatHoldEvents.AnyAsync(
            e =>
                e.ShowtimeId == seat.ShowtimeId
                && e.SeatId == seat.SeatId
                && e.Type == SeatHoldEventType.Held
                && e.OccurredAt == first.CreatedAt,
            cancellationToken
        );
    }
}
