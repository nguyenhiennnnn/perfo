using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed partial class ShowtimeRoomChangeSeedGroup
{
    private const string DowngradeNote =
        "Phòng mới ít ghế VIP hơn, một số ghế VIP chuyển sang ghế thường nên hoàn chênh lệch hạng ghế";
    private const int SeatsPerDowngradeOrder = 2;
    private const int DowngradeLeadMinutes = 90;
    private const int RefundDelayMinutes = 20;
    private const int VoidDelayMinutes = 45;

    private sealed record DowngradeOrder(
        string Code,
        string CustomerEmail,
        int CreatedMinutesBeforeChange,
        RoomChangeRefundStatus DueStatus
    );

    private sealed record DowngradeSetup(
        Plan Pre,
        IReadOnlyList<IReadOnlyList<int>> SeatIdsByOrder,
        IReadOnlyDictionary<int, int> Overrides
    );

    private static readonly DowngradeOrder[] DowngradeOrders =
    [
        new(
            OrderSeedCodes.RoomChangeDuePending,
            SeedEmails.Customer1,
            150,
            RoomChangeRefundStatus.Pending
        ),
        new(
            OrderSeedCodes.RoomChangeDueRefunded,
            SeedEmails.Customer2,
            120,
            RoomChangeRefundStatus.Refunded
        ),
        new(
            OrderSeedCodes.RoomChangeDueVoided,
            SeedEmails.Customer3,
            180,
            RoomChangeRefundStatus.Voided
        ),
    ];

    private static async Task<int> SeedDowngradeAsync(
        OrderSeedContext c,
        IReadOnlyList<RoomInfo> rooms,
        HashSet<int> usedShowtimeIds
    )
    {
        var db = c.Db;
        if (await db.ShowtimeRoomChanges.AnyAsync(x => x.Note == DowngradeNote, c.Token))
            return 0;

        foreach (var order in DowngradeOrders)
        {
            if (await c.ExistsAsync(order.Code))
                return 0;

            if (!c.Buyers.ContainsKey(order.CustomerEmail))
            {
                c.Logger.LogWarning(
                    "Skip seeding downgrade room change: customer {Email} not found.",
                    order.CustomerEmail
                );
                return 0;
            }
        }

        var setup = await FindDowngradeAsync(c, rooms, usedShowtimeIds);
        if (setup is null)
        {
            c.Logger.LogWarning(
                "Skip seeding downgrade room change: no suitable showtime and target room."
            );
            return 0;
        }

        var candidate = setup.Pre.Showtime;
        var changedAt = setup.Pre.ChangedAt;
        for (var i = 0; i < DowngradeOrders.Length; i++)
            await SeedDowngradeOrderAsync(
                c,
                candidate,
                DowngradeOrders[i],
                setup.SeatIdsByOrder[i],
                changedAt
            );

        var plan = await TryPlanAsync(
            c,
            candidate,
            setup.Pre.Target,
            new PlanOptions(setup.Overrides, c.Now, changedAt)
        );
        if (plan is null)
        {
            c.Logger.LogWarning(
                "Skip applying downgrade room change on showtime {ShowtimeId}: plan no longer valid.",
                candidate.ShowtimeId
            );
            return 0;
        }

        plan = await WithDuesAsync(c, plan);
        await ApplyAsync(c, plan, DowngradeNote);
        await RecordDueRefundsAsync(c, plan);
        usedShowtimeIds.Add(candidate.ShowtimeId);
        return 1;
    }

    private static async Task<DowngradeSetup?> FindDowngradeAsync(
        OrderSeedContext c,
        IReadOnlyList<RoomInfo> rooms,
        HashSet<int> usedShowtimeIds
    )
    {
        var options = new PlanOptions(
            new Dictionary<int, int>(),
            c.Now.AddMinutes(-DowngradeLeadMinutes),
            null
        );
        var candidates = await LoadCandidatesAsync(c, usedShowtimeIds);
        foreach (var candidate in candidates)
        {
            foreach (var target in rooms.Where(r => r.RoomId != candidate.RoomId))
            {
                var pre = await TryPlanAsync(c, candidate, target, options);
                if (pre is null)
                    continue;

                var setup = await PickDowngradeSeatsAsync(c, pre);
                if (setup is not null)
                    return setup;
            }
        }

        return null;
    }

    private static async Task<DowngradeSetup?> PickDowngradeSeatsAsync(OrderSeedContext c, Plan pre)
    {
        var total = SeatsPerDowngradeOrder * DowngradeOrders.Length;
        var minMultiplier = pre.Targets.Min(t => t.Multiplier);
        var usedTargetIds = pre
            .Mappings.Where(m => m.TargetId is not null)
            .Select(m => m.TargetId!.Value)
            .ToHashSet();
        var standard = pre
            .Targets.Where(t =>
                !t.IsCouple && t.Multiplier == minMultiplier && !usedTargetIds.Contains(t.SeatId)
            )
            .ToList();
        var premiumIds = pre
            .Sources.Where(s =>
                s.Status == ShowtimeSeatStatus.Available
                && !s.HasOrders
                && !s.IsCouple
                && s.Multiplier > minMultiplier
            )
            .Select(s => s.ShowtimeSeatId)
            .ToList();
        if (premiumIds.Count < total || standard.Count < total)
            return null;

        var available = await c
            .Db.ShowtimeSeats.AsNoTracking()
            .Include(ss => ss.Seat)
            .Where(ss => premiumIds.Contains(ss.ShowtimeSeatId))
            .OrderBy(ss => ss.Seat.SeatRow)
            .ThenBy(ss => ss.Seat.SeatNumber)
            .ToListAsync(c.Token);

        var seatIdsByOrder = new List<IReadOnlyList<int>>();
        var overrides = new Dictionary<int, int>();
        foreach (var _ in DowngradeOrders)
        {
            var block = OrderSeedPool.PickBlock(available, SeatsPerDowngradeOrder);
            if (block is null)
                return null;

            foreach (var seat in block)
            {
                available.Remove(seat);
                var nearest = standard
                    .OrderBy(t =>
                        Math.Abs(
                            ShowtimeSeatRemapper.RowIndex(t.Row)
                                - ShowtimeSeatRemapper.RowIndex(seat.Seat.SeatRow)
                        ) * 3
                        + Math.Abs(t.Number - seat.Seat.SeatNumber)
                    )
                    .ThenBy(t => t.SeatId)
                    .First();
                standard.Remove(nearest);
                overrides[seat.ShowtimeSeatId] = nearest.SeatId;
            }

            seatIdsByOrder.Add([.. block.Select(s => s.ShowtimeSeatId)]);
        }

        return new DowngradeSetup(pre, seatIdsByOrder, overrides);
    }

    private static async Task SeedDowngradeOrderAsync(
        OrderSeedContext c,
        Candidate candidate,
        DowngradeOrder spec,
        IReadOnlyList<int> showtimeSeatIds,
        DateTime changedAt
    )
    {
        var db = c.Db;
        var buyer = c.Buyers[spec.CustomerEmail];
        var seats = await db
            .ShowtimeSeats.Include(ss => ss.Seat)
            .Where(ss => showtimeSeatIds.Contains(ss.ShowtimeSeatId))
            .OrderBy(ss => ss.Seat.SeatRow)
            .ThenBy(ss => ss.Seat.SeatNumber)
            .ToListAsync(c.Token);

        var showtime = new SeedShowtime(
            candidate.ShowtimeId,
            null,
            candidate.StartTime,
            candidate.EndTime,
            ShowtimeStatus.Scheduled
        );
        var createdAt = changedAt.AddMinutes(-spec.CreatedMinutesBeforeChange);
        var paidAt = createdAt.AddMinutes(3);
        var order = OrderSeedKit.NewOrder(
            spec.Code,
            OrderType.Ticket,
            SalesChannel.Online,
            createdAt,
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        var tickets = OrderSeedKit.AddTickets(order, new SeedSeatAllocation(showtime, seats));
        OrderSeedKit.ApplyTierDiscount(
            order,
            await OrderSeedKit.ResolveTierAsync(db, buyer.UserId, c.Now, c.Token)
        );
        OrderSeedKit.FinalizeAmounts(order);

        var charge = OrderSeedKit.AddGatewayCharge(
            order,
            PaymentMethod.VNPay,
            order.FinalAmount,
            paidAt
        );

        if (spec.DueStatus == RoomChangeRefundStatus.Voided)
        {
            var cancelledAt = changedAt.AddMinutes(VoidDelayMinutes);
            OrderSeedKit.IssueTickets(order, tickets, keepSeatsBooked: false);
            OrderSeedKit.AddRefund(
                order,
                charge,
                order.FinalAmount,
                cancelledAt,
                buyer.UserId,
                string.Format(Messages.Refund_RoomChangeCancelDescription, spec.Code),
                1
            );
            OrderSeedKit.MarkCancelled(
                order,
                CancelReason.RoomClosed,
                CancelledBy.Customer,
                cancelledAt
            );
            await c.SaveAsync(order, paidAt, [order.FinalAmount]);
            return;
        }

        OrderSeedKit.IssueTickets(order, tickets, keepSeatsBooked: true);
        order.Status = OrderStatus.Confirmed;
        await c.SaveAsync(order, paidAt, []);
    }

    private static async Task<Plan> WithDuesAsync(OrderSeedContext c, Plan plan)
    {
        var db = c.Db;
        var showtimeId = plan.Showtime.ShowtimeId;
        var voidedCode = OrderSeedCodes.RoomChangeDueVoided;

        var lines = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Ticket
                && l.ShowtimeId == showtimeId
                && l.ShowtimeSeatId != null
                && l.Quantity > l.RefundedQuantity
                && (l.Order.Status == OrderStatus.Confirmed || l.Order.OrderCode == voidedCode)
            )
            .Select(l => new
            {
                l.OrderLineId,
                l.OrderId,
                l.Order.OrderCode,
                ShowtimeSeatId = l.ShowtimeSeatId!.Value,
                l.PaidAmount,
                l.RefundedAmount,
            })
            .ToListAsync(c.Token);

        var sourcesById = plan.Sources.ToDictionary(s => s.ShowtimeSeatId);
        var targetsById = plan.Targets.ToDictionary(t => t.SeatId);
        var targetBySource = plan
            .Mappings.Where(m => m.TargetId is not null)
            .ToDictionary(m => m.SourceId, m => m.TargetId!.Value);
        var statusByCode = DowngradeOrders.ToDictionary(o => o.Code, o => o.DueStatus);

        var dues = new List<DueSeed>();
        foreach (var line in lines)
        {
            if (
                !targetBySource.TryGetValue(line.ShowtimeSeatId, out var targetSeatId)
                || !sourcesById.TryGetValue(line.ShowtimeSeatId, out var source)
            )
                continue;

            var target = targetsById[targetSeatId];
            var remaining = line.PaidAmount - line.RefundedAmount;
            if (
                target.Multiplier >= source.Multiplier
                || source.Multiplier <= 0m
                || remaining <= 0m
            )
                continue;

            var amount = OrderPricing.RoundToDong(
                remaining * (source.Multiplier - target.Multiplier) / source.Multiplier
            );
            if (amount <= 0m)
                continue;

            dues.Add(
                new DueSeed(
                    line.OrderId,
                    line.OrderLineId,
                    source.SeatId,
                    target.SeatId,
                    amount,
                    statusByCode.GetValueOrDefault(line.OrderCode, RoomChangeRefundStatus.Pending)
                )
            );
        }

        var voided = await db
            .Orders.AsNoTracking()
            .Where(o => o.OrderCode == voidedCode)
            .Select(o => new
            {
                o.OrderId,
                o.UserId,
                Email = o.User != null ? o.User.Email : null,
                o.CreatedAt,
            })
            .FirstAsync(c.Token);
        var keepPriceSeatIds = lines
            .Where(l => l.OrderCode == voidedCode)
            .Select(l => l.ShowtimeSeatId)
            .ToHashSet();

        return plan with
        {
            Orders =
            [
                .. plan.Orders,
                new AffectedOrder(
                    voided.OrderId,
                    voided.UserId,
                    !string.IsNullOrEmpty(voided.Email),
                    voided.CreatedAt
                ),
            ],
            Dues = dues,
            KeepPriceSeatIds = keepPriceSeatIds,
        };
    }

    private static async Task RecordDueRefundsAsync(OrderSeedContext c, Plan plan)
    {
        var db = c.Db;
        var refundedAt = plan.ChangedAt.AddMinutes(RefundDelayMinutes);
        var refundedGroups = (plan.Dues ?? [])
            .Where(d => d.Status == RoomChangeRefundStatus.Refunded)
            .GroupBy(d => d.OrderId);

        foreach (var group in refundedGroups)
        {
            var orderId = group.Key;
            var order = await db
                .Orders.Include(o => o.Lines)
                .Include(o => o.PaymentTransactions)
                .FirstAsync(o => o.OrderId == orderId, c.Token);
            var charge = order.PaymentTransactions.First(t =>
                t.Type == PaymentTransactionType.Charge && t.Status == PaymentStatus.Success
            );
            var note = string.Format(Messages.Refund_RoomChangeDueDescription, order.OrderCode);

            var index = 1;
            foreach (var due in group)
            {
                var line = order.Lines.First(l => l.OrderLineId == due.OrderLineId);
                line.RefundedAmount += due.Amount;
                var refund = OrderSeedKit.AddRefund(
                    order,
                    charge,
                    due.Amount,
                    refundedAt,
                    c.AdminUserId,
                    note,
                    index++
                );
                refund.GatewayTransactionId = null;
            }

            await db.SaveChangesAsync(c.Token);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task RefreshPacesAsync(
        OrderSeedContext c,
        int showtimeId,
        DateTime startTime
    )
    {
        var db = c.Db;
        var paces = await db
            .ShowtimeSalesPaces.Where(p => p.ShowtimeId == showtimeId)
            .ToListAsync(c.Token);
        if (paces.Count == 0)
            return;

        var sellable = await db
            .ShowtimeSeats.WhereSellable()
            .CountAsync(ss => ss.ShowtimeId == showtimeId, c.Token);
        var lines = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Ticket
                && l.ShowtimeId == showtimeId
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
            .ToListAsync(c.Token);

        foreach (var pace in paces)
        {
            var markTime = startTime.AddMinutes(-pace.MarkMinutesBeforeStart);
            var sold = lines
                .Where(l =>
                    (l.FirstPaidAt ?? l.OrderCreatedAt) <= markTime
                    && (
                        l.OrderStatus == OrderStatus.Confirmed
                        || (l.CancelledAt is { } cancelledAt && cancelledAt > markTime)
                    )
                )
                .Sum(l => l.Quantity);
            pace.TicketsSold = sold;
            pace.SellableSeats = sellable;
            pace.SoldPercent =
                sellable > 0
                    ? Math.Min(
                        100m,
                        Math.Round(sold * 100m / sellable, 2, MidpointRounding.AwayFromZero)
                    )
                    : 0m;
            pace.UpdatedAt = c.Now;
        }

        await db.SaveChangesAsync(c.Token);
    }
}
