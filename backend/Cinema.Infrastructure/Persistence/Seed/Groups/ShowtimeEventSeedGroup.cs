using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ShowtimeEventSeedGroup : ISeedGroup
{
    private const string AdultTicketType = "Người lớn";
    private const string StudentTicketType = "Học sinh - sinh viên";

    private enum EventRole
    {
        Past,
        Upcoming,
        EarlyAccess,
    }

    private enum OrderKind
    {
        CheckedIn,
        Confirmed,
        Cancelled,
        Pending,
        Expired,
    }

    private sealed record EventSpec(
        EventRole Role,
        PricingAdjustmentMode Mode,
        decimal Value,
        int MaxTicketsPerCustomer,
        int AdultQuota,
        int StudentQuota,
        bool AllowMembershipFreeTickets
    );

    private sealed record OrderPlan(
        EventRole Role,
        string Code,
        string CustomerEmail,
        int Seats,
        OrderKind Kind,
        Func<SeedShowtime, DateTime, DateTime> CreatedAt
    );

    private sealed record EventSale(
        int ShowtimeId,
        int Quantity,
        DateTime PaidAt,
        DateTime? CancelledAt
    );

    private static readonly EventSpec[] Specs =
    [
        new(EventRole.Past, PricingAdjustmentMode.Multiplier, 1.3m, 6, 30, 15, false),
        new(EventRole.Upcoming, PricingAdjustmentMode.Amount, 40_000m, 4, 20, 10, false),
        new(EventRole.EarlyAccess, PricingAdjustmentMode.Multiplier, 1.5m, 2, 40, 20, true),
    ];

    private static readonly OrderPlan[] Plans =
    [
        new(
            EventRole.Past,
            OrderSeedCodes.EventPastCheckedIn,
            SeedEmails.Customer1,
            3,
            OrderKind.CheckedIn,
            (showtime, _) => showtime.StartTime.AddDays(-3)
        ),
        new(
            EventRole.Past,
            OrderSeedCodes.EventPastNoShow,
            SeedEmails.Customer2,
            2,
            OrderKind.Confirmed,
            (showtime, _) => showtime.StartTime.AddDays(-2)
        ),
        new(
            EventRole.Past,
            OrderSeedCodes.EventPastCancelled,
            SeedEmails.Customer3,
            2,
            OrderKind.Cancelled,
            (showtime, _) => showtime.StartTime.AddHours(-60)
        ),
        new(
            EventRole.Upcoming,
            OrderSeedCodes.EventUpcomingConfirmed,
            SeedEmails.Customer4,
            2,
            OrderKind.Confirmed,
            (_, now) => now.AddHours(-6)
        ),
        new(
            EventRole.Upcoming,
            OrderSeedCodes.EventUpcomingPending,
            SeedEmails.Customer2,
            2,
            OrderKind.Pending,
            (_, now) => now.AddMinutes(-4)
        ),
        new(
            EventRole.Upcoming,
            OrderSeedCodes.EventUpcomingExpired,
            SeedEmails.Customer1,
            2,
            OrderKind.Expired,
            (_, now) => now.AddHours(-3)
        ),
    ];

    public string Name => "showtime-events";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        var db = context.Db;
        if (await db.ShowtimeEventSettings.AnyAsync(cancellationToken))
            return;

        var ticketTypes = await db
            .TicketTypes.AsNoTracking()
            .Where(t => t.IsActive && (t.Name == AdultTicketType || t.Name == StudentTicketType))
            .ToDictionaryAsync(t => t.Name, t => t.TicketTypeId, cancellationToken);
        if (
            !ticketTypes.TryGetValue(AdultTicketType, out var adultTypeId)
            || !ticketTypes.TryGetValue(StudentTicketType, out var studentTypeId)
        )
        {
            context.Logger.LogWarning("Skip seeding showtime events: ticket types not found.");
            return;
        }

        var topTierId = await db
            .MembershipTiers.AsNoTracking()
            .OrderByDescending(t => t.MinPoints)
            .Select(t => (int?)t.TierId)
            .FirstOrDefaultAsync(cancellationToken);

        var picked = new Dictionary<EventRole, SeedShowtime>();
        foreach (var spec in Specs)
        {
            var showtime = await PickAsync(db, c.Now, spec.Role, cancellationToken);
            if (showtime is null)
            {
                context.Logger.LogWarning(
                    "Skip seeding {Role} showtime event: no suitable showtime.",
                    spec.Role
                );
                continue;
            }

            picked[spec.Role] = showtime;
        }

        if (picked.Count == 0)
            return;

        var showtimeIds = picked.Values.Select(s => s.ShowtimeId).ToList();
        var showtimes = await db
            .Showtimes.Where(s => showtimeIds.Contains(s.ShowtimeId))
            .ToListAsync(cancellationToken);

        foreach (var spec in Specs)
        {
            if (!picked.TryGetValue(spec.Role, out var seedShowtime))
                continue;

            var early = spec.Role == EventRole.EarlyAccess;
            var tierIds =
                early && topTierId.HasValue ? new List<int> { topTierId.Value } : new List<int>();

            showtimes.First(s => s.ShowtimeId == seedShowtime.ShowtimeId).Kind = ShowtimeKind.Event;
            db.ShowtimeEventSettings.Add(
                new ShowtimeEventSetting
                {
                    ShowtimeId = seedShowtime.ShowtimeId,
                    AdjustmentMode = spec.Mode,
                    AdjustmentValue = spec.Value,
                    MaxTicketsPerCustomer = spec.MaxTicketsPerCustomer,
                    GeneralSaleStartTime = early ? c.Now.AddHours(36) : null,
                    EarlyAccessTierIds = tierIds,
                    EarlyAccessPaidMembers = early,
                    EarlyAccessMovieInterest = early,
                    AllowMembershipFreeTickets = spec.AllowMembershipFreeTickets,
                    CreatedAt = c.Now.AddDays(-2),
                    TicketQuotas = new List<ShowtimeEventTicketQuota>
                    {
                        new()
                        {
                            ShowtimeId = seedShowtime.ShowtimeId,
                            TicketTypeId = adultTypeId,
                            MaxTickets = spec.AdultQuota,
                        },
                        new()
                        {
                            ShowtimeId = seedShowtime.ShowtimeId,
                            TicketTypeId = studentTypeId,
                            MaxTickets = spec.StudentQuota,
                        },
                    },
                }
            );
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        var sales = new List<EventSale>();
        var orders = 0;
        foreach (var plan in Plans)
        {
            if (!picked.TryGetValue(plan.Role, out var showtime))
                continue;

            var spec = Specs.First(s => s.Role == plan.Role);
            var draft = await DraftAsync(c, spec, showtime, plan, adultTypeId);
            if (draft is null)
                continue;

            await SaveAsync(c, draft, plan, sales);
            orders++;
        }

        await RefreshPacesAsync(db, picked.Values.ToList(), sales, c.Now, cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Events} showtime events and {Orders} event orders.",
            picked.Count,
            orders
        );
    }

    private static async Task<SeedShowtime?> PickAsync(
        AppDbContext db,
        DateTime now,
        EventRole role,
        CancellationToken cancellationToken
    )
    {
        var pastFrom = now.AddDays(-6);
        var pastTo = now.AddMinutes(-5);
        var upcomingFrom = now.AddDays(2);
        var upcomingTo = now.AddDays(4);
        var earlyTo = now.AddDays(8);

        var query = db
            .Showtimes.AsNoTracking()
            .Where(s =>
                s.Kind == ShowtimeKind.Regular
                && s.RoomRentalRequestId == null
                && !s.OrderLines.Any()
                && !db.ShowtimeEventSettings.Any(e => e.ShowtimeId == s.ShowtimeId)
            );
        query = role switch
        {
            EventRole.Past => query.Where(s =>
                s.Status != ShowtimeStatus.Cancelled && s.EndTime < pastTo && s.StartTime > pastFrom
            ),
            EventRole.Upcoming => query.Where(s =>
                s.Status == ShowtimeStatus.Scheduled
                && s.StartTime > upcomingFrom
                && s.StartTime <= upcomingTo
            ),
            _ => query.Where(s =>
                s.Status == ShowtimeStatus.Scheduled
                && s.StartTime > upcomingTo
                && s.StartTime <= earlyTo
            ),
        };

        var rows = await query
            .OrderBy(s => s.StartTime)
            .Select(s => new SeedShowtime(
                s.ShowtimeId,
                s.Room.ScreenType != null ? s.Room.ScreenType.Name : null,
                s.StartTime,
                s.EndTime,
                s.Status
            ))
            .ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : rows[rows.Count / 2];
    }

    private static async Task<SeedDraft?> DraftAsync(
        OrderSeedContext c,
        EventSpec spec,
        SeedShowtime showtime,
        OrderPlan plan,
        int adultTypeId
    )
    {
        if (await c.ExistsAsync(plan.Code))
            return null;

        if (!c.Buyers.TryGetValue(plan.CustomerEmail, out var buyer))
        {
            c.Logger.LogWarning(
                "Skip seeding order {OrderCode}: customer {Email} not found.",
                plan.Code,
                plan.CustomerEmail
            );
            return null;
        }

        var block = await PickSeatsAsync(c.Db, showtime.ShowtimeId, plan.Seats, c.Token);
        if (block is null)
        {
            c.Logger.LogWarning(
                "Skip seeding order {OrderCode}: no free seats on showtime {ShowtimeId}.",
                plan.Code,
                showtime.ShowtimeId
            );
            return null;
        }

        var allocation = new SeedSeatAllocation(showtime, block);
        var order = OrderSeedKit.NewOrder(
            plan.Code,
            OrderType.Ticket,
            SalesChannel.Online,
            plan.CreatedAt(showtime, c.Now),
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        var tickets = OrderSeedKit.AddTickets(order, allocation);
        foreach (var ticket in tickets)
        {
            var price = EventPrice(ticket.Seat.Price, spec, c.Settings);
            ticket.Line.TicketTypeId = adultTypeId;
            ticket.Line.UnitListPrice = price;
            ticket.Line.LockedUnitPrice = price;
            ticket.Line.PaidAmount = price;
        }

        OrderSeedKit.ApplyTierDiscount(
            order,
            await OrderSeedKit.ResolveTierAsync(c.Db, buyer.UserId, c.Now, c.Token)
        );
        OrderSeedKit.FinalizeAmounts(order);

        return new SeedDraft(order, allocation, tickets, buyer, null);
    }

    private static async Task SaveAsync(
        OrderSeedContext c,
        SeedDraft draft,
        OrderPlan plan,
        List<EventSale> sales
    )
    {
        var order = draft.Order;
        var showtime = draft.Allocation.Showtime;
        var quantity = draft.Tickets.Count;
        var paidAt = order.CreatedAt.AddMinutes(3);

        switch (plan.Kind)
        {
            case OrderKind.CheckedIn:
            case OrderKind.Confirmed:
                OrderSeedKit.AddGatewayCharge(order, PaymentMethod.VNPay, order.FinalAmount, paidAt);
                OrderSeedKit.IssueTickets(order, draft.Tickets, keepSeatsBooked: true);
                if (plan.Kind == OrderKind.CheckedIn)
                    OrderSeedKit.CheckIn(draft.Tickets, showtime.StartTime.AddMinutes(-10));

                order.Status = OrderStatus.Confirmed;
                sales.Add(new EventSale(showtime.ShowtimeId, quantity, paidAt, null));
                await c.SaveAsync(order, paidAt, []);
                break;

            case OrderKind.Cancelled:
                var cancelledAt = showtime.StartTime.AddHours(-30);
                var charge = OrderSeedKit.AddGatewayCharge(
                    order,
                    PaymentMethod.VNPay,
                    order.FinalAmount,
                    paidAt
                );
                OrderSeedKit.IssueTickets(order, draft.Tickets, keepSeatsBooked: false);

                var refunds = new List<decimal>();
                var refundAmount = Math.Min(
                    order.FinalAmount,
                    OrderPricing.RoundToDong(order.FinalAmount * c.Settings.CancelRefundPercent / 100m)
                );
                if (refundAmount > 0m)
                {
                    OrderSeedKit.AddRefund(
                        order,
                        charge,
                        refundAmount,
                        cancelledAt,
                        draft.Buyer?.UserId,
                        OrderSeedContext.CancelOrderNote(order.OrderCode),
                        1
                    );
                    refunds.Add(refundAmount);
                }

                OrderSeedKit.MarkCancelled(
                    order,
                    CancelReason.CustomerChangedMind,
                    CancelledBy.Customer,
                    cancelledAt
                );
                sales.Add(new EventSale(showtime.ShowtimeId, quantity, paidAt, cancelledAt));
                await c.SaveAsync(order, paidAt, refunds);
                break;

            case OrderKind.Pending:
                OrderSeedKit.HoldSeats(order, draft.Tickets);
                order.Status = OrderStatus.Pending;
                await c.SaveAsync(order, null, [], draft.Tickets);
                break;

            default:
                OrderSeedKit.AddFailedGatewayCharge(
                    order,
                    PaymentMethod.VNPay,
                    order.FinalAmount,
                    order.CreatedAt.AddMinutes(1)
                );
                order.Status = OrderStatus.Expired;
                await c.SaveAsync(order, null, []);
                break;
        }
    }

    private static async Task<List<ShowtimeSeat>?> PickSeatsAsync(
        AppDbContext db,
        int showtimeId,
        int count,
        CancellationToken cancellationToken
    )
    {
        var ordered = await db
            .OrderLines.Where(l => l.ShowtimeId == showtimeId && l.ShowtimeSeatId != null)
            .Select(l => l.ShowtimeSeatId!.Value)
            .ToListAsync(cancellationToken);
        var available = await db
            .ShowtimeSeats.Include(ss => ss.Seat)
            .Where(ss =>
                ss.ShowtimeId == showtimeId
                && ss.Status == ShowtimeSeatStatus.Available
                && !ordered.Contains(ss.ShowtimeSeatId)
            )
            .OrderBy(ss => ss.Seat.SeatRow)
            .ThenBy(ss => ss.Seat.SeatNumber)
            .ToListAsync(cancellationToken);
        return OrderSeedPool.PickBlock(available, count);
    }

    private static decimal EventPrice(decimal seatPrice, EventSpec spec, CinemaSettings settings)
    {
        var step = settings.TicketPriceRoundingStep > 0m ? settings.TicketPriceRoundingStep : 1m;
        var price =
            spec.Mode == PricingAdjustmentMode.Multiplier
                ? RoundToStep(seatPrice * spec.Value, step)
                : RoundToStep(seatPrice, step) + OrderPricing.RoundToDong(spec.Value);
        return price >= settings.MinTicketPrice
            ? price
            : OrderSeedKit.RoundUpTo(settings.MinTicketPrice, step);
    }

    private static decimal RoundToStep(decimal value, decimal step) =>
        Math.Round(value / step, MidpointRounding.AwayFromZero) * step;

    private static async Task RefreshPacesAsync(
        AppDbContext db,
        IReadOnlyList<SeedShowtime> showtimes,
        IReadOnlyList<EventSale> sales,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var ids = showtimes.Select(s => s.ShowtimeId).ToList();
        var paces = await db
            .ShowtimeSalesPaces.Where(p => ids.Contains(p.ShowtimeId))
            .ToListAsync(cancellationToken);
        if (paces.Count == 0)
            return;

        var starts = showtimes.ToDictionary(s => s.ShowtimeId, s => s.StartTime);
        foreach (var pace in paces)
        {
            var markTime = starts[pace.ShowtimeId].AddMinutes(-pace.MarkMinutesBeforeStart);
            var sold = sales
                .Where(s =>
                    s.ShowtimeId == pace.ShowtimeId
                    && s.PaidAt <= markTime
                    && (s.CancelledAt is null || s.CancelledAt > markTime)
                )
                .Sum(s => s.Quantity);
            pace.TicketsSold = sold;
            pace.SoldPercent =
                pace.SellableSeats > 0
                    ? Math.Min(
                        100m,
                        Math.Round(sold * 100m / pace.SellableSeats, 2, MidpointRounding.AwayFromZero)
                    )
                    : 0m;
            pace.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }
}
