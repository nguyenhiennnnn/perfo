using Cinema.Application.Services.Audit;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class DailyClosingSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260302;
    private const int ExtraVarianceChancePercent = 15;

    private static readonly decimal[] ExtraVariances = [-50_000m, -30_000m, -20_000m, 10_000m, 20_000m];

    public string Name => "daily-closings";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        if (await db.DailyClosings.AnyAsync(cancellationToken))
            return;

        if (!await db.CounterShifts.AnyAsync(cancellationToken))
            return;

        var cinema = await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var opening = cinema?.OpeningTime;
        var closing = cinema?.ClosingTime;
        var now = DateTime.UtcNow;
        var today = BusinessDay.Of(now, opening, closing);

        var adminUserId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        if (adminUserId is null)
            return;

        var shiftRows = await db
            .CounterShifts.AsNoTracking()
            .Select(s => new
            {
                s.CounterShiftId,
                s.OpenedAt,
                s.OpeningCash,
                s.Status,
                s.ExpectedCash,
                s.CountedCash,
                s.Variance,
                EmployeeName = s.Employee.User.FullName,
            })
            .ToListAsync(cancellationToken);

        var cashRows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.CounterShiftId != null
                && t.Method == PaymentMethod.Cash
                && t.Status == PaymentStatus.Success
            )
            .Select(t => new
            {
                ShiftId = t.CounterShiftId ?? 0,
                t.Type,
                t.Amount,
                t.AmountReceived,
                t.ChangeGiven,
            })
            .ToListAsync(cancellationToken);
        var cashByShift = cashRows.ToLookup(r => r.ShiftId);

        var shifts = shiftRows
            .Select(s =>
            {
                var rows = cashByShift[s.CounterShiftId].ToList();
                var charges = rows.Where(r => r.Type == PaymentTransactionType.Charge).ToList();
                var refunds = rows.Where(r => r.Type == PaymentTransactionType.Refund).ToList();
                var collected = charges.Sum(r => r.AmountReceived ?? r.Amount);
                var refunded = refunds.Sum(r => r.Amount);
                var change = charges.Sum(r => r.ChangeGiven ?? 0m);
                return (
                    Day: BusinessDay.Of(s.OpenedAt, opening, closing),
                    Shift: new ClosingShift(
                        s.CounterShiftId,
                        s.EmployeeName,
                        s.Status,
                        s.OpeningCash,
                        s.ExpectedCash ?? s.OpeningCash + collected - refunded - change,
                        s.CountedCash,
                        s.Variance,
                        collected,
                        refunded,
                        change
                    )
                );
            })
            .ToLookup(x => x.Day, x => x.Shift);

        var transactionRows = await db
            .PaymentTransactions.AsNoTracking()
            .Select(t => new
            {
                t.OrderId,
                Channel = t.Order.Channel,
                t.Method,
                t.Type,
                t.Status,
                t.Amount,
                At = t.CompletedAt ?? t.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        var orderRows = await db
            .Orders.AsNoTracking()
            .Select(o => new
            {
                o.OrderId,
                o.Type,
                o.Channel,
                o.Status,
                o.CreatedAt,
                o.CancelledAt,
            })
            .ToListAsync(cancellationToken);

        var successByOrder = transactionRows
            .Where(t => t.Status == PaymentStatus.Success)
            .ToLookup(t => t.OrderId);
        var refundOrPendingByOrder = transactionRows
            .Where(t =>
                t.Type == PaymentTransactionType.Refund
                && (t.Status == PaymentStatus.Success || t.Status == PaymentStatus.Pending)
            )
            .GroupBy(t => t.OrderId)
            .ToDictionary(g => g.Key, g => g.Sum(t => t.Amount));

        var orders = orderRows.ToDictionary(
            o => o.OrderId,
            o =>
            {
                var success = successByOrder[o.OrderId].ToList();
                var charges = success.Where(t => t.Type == PaymentTransactionType.Charge).ToList();
                return new ClosingOrder(
                    o.OrderId,
                    o.Type,
                    o.Channel,
                    o.Status,
                    o.CreatedAt,
                    o.CancelledAt,
                    charges.Sum(t => t.Amount),
                    success.Where(t => t.Type == PaymentTransactionType.Refund).Sum(t => t.Amount),
                    refundOrPendingByOrder.GetValueOrDefault(o.OrderId),
                    charges.Count > 0 ? charges.Min(t => t.At) : (DateTime?)null
                );
            }
        );

        var weightsByOrder = successByOrder.ToDictionary(
            g => g.Key,
            g =>
                DailyClosingSeedSnapshot.MethodWeights(
                    g.Select(t => new ClosingTransaction(t.OrderId, t.Channel, t.Method, t.Type, t.Amount))
                        .ToList()
                )
        );

        var exchangedOut = (
            await db
                .OrderExchanges.AsNoTracking()
                .Select(e => e.OldOrderLineId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        var lineRows = await db
            .OrderLines.AsNoTracking()
            .Where(l => l.Order.Status == OrderStatus.Confirmed || l.Order.Status == OrderStatus.Cancelled)
            .Select(l => new
            {
                l.OrderLineId,
                l.OrderId,
                l.LineType,
                l.PaidAmount,
                l.RefundedAmount,
                l.ShowtimeId,
                ShowtimeStart = l.Showtime != null ? l.Showtime.StartTime : (DateTime?)null,
                ShowtimeRegular = l.Showtime != null && l.Showtime.Kind == ShowtimeKind.Regular,
                Tier = l
                    .AdjustmentAllocations.Where(a => a.Adjustment.Type == PriceAdjustmentType.TierDiscount)
                    .Sum(a => (decimal?)a.Amount) ?? 0m,
                Promotion = l
                    .AdjustmentAllocations.Where(a => a.Adjustment.Type == PriceAdjustmentType.Promotion)
                    .Sum(a => (decimal?)a.Amount) ?? 0m,
                Total = l.AdjustmentAllocations.Sum(a => (decimal?)a.Amount) ?? 0m,
            })
            .ToListAsync(cancellationToken);

        var dayLines = new List<(DateOnly Day, ClosingLine Line)>();
        foreach (var l in lineRows)
        {
            if (!orders.TryGetValue(l.OrderId, out var order))
                continue;

            var hasShowtime = l.ShowtimeId is not null;
            if (hasShowtime)
            {
                if (
                    !l.ShowtimeRegular
                    || exchangedOut.Contains(l.OrderLineId)
                    || (l.LineType != OrderLineType.Ticket && l.LineType != OrderLineType.Combo)
                )
                    continue;
            }
            else if (
                !(
                    l.LineType == OrderLineType.Combo
                    || l.LineType == OrderLineType.GiftCard
                    || (l.LineType == OrderLineType.Fee && order.Type == OrderType.Supplement)
                )
            )
                continue;

            if (order.Status == OrderStatus.Cancelled && order.Charged <= 0m)
                continue;

            var share = DailyClosingSeedSnapshot.RefundShare(
                order.Status,
                l.PaidAmount,
                l.RefundedAmount,
                order.Charged,
                order.Refunded
            );
            var kind = l.LineType switch
            {
                OrderLineType.Combo => ClosingRevenueKind.Combo,
                OrderLineType.GiftCard => ClosingRevenueKind.GiftCard,
                _ => ClosingRevenueKind.Ticket,
            };
            var net =
                kind == ClosingRevenueKind.Combo
                    ? Math.Max(0m, l.PaidAmount - share)
                    : l.PaidAmount - share;
            var date = BusinessDay.Of(
                hasShowtime ? l.ShowtimeStart!.Value : order.FirstPaidAt ?? order.CreatedAt,
                opening,
                closing
            );
            dayLines.Add(
                (
                    date,
                    new ClosingLine(
                        l.OrderId,
                        order.Channel,
                        kind,
                        net,
                        l.Tier,
                        l.Promotion,
                        Math.Max(0m, l.Total - l.Tier - l.Promotion),
                        kind == ClosingRevenueKind.Ticket && hasShowtime ? share : 0m
                    )
                )
            );
        }

        var linesByDay = dayLines.ToLookup(x => x.Day, x => x.Line);
        var transactionsByDay = transactionRows
            .Where(t => t.Status == PaymentStatus.Success)
            .ToLookup(
                t => BusinessDay.Of(t.At, opening, closing),
                t => new ClosingTransaction(t.OrderId, t.Channel, t.Method, t.Type, t.Amount)
            );
        var createdByDay = orders.Values.ToLookup(o => BusinessDay.Of(o.CreatedAt, opening, closing));
        var cancelledByDay = orders
            .Values.Where(o =>
                o.Status == OrderStatus.Cancelled && o.Charged > 0m && o.CancelledAt is not null
            )
            .ToLookup(o => BusinessDay.Of(o.CancelledAt!.Value, opening, closing));

        var days = createdByDay
            .Select(g => g.Key)
            .Concat(shifts.Select(g => g.Key))
            .Where(d => d < today)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var random = new Random(RandomSeed);
        var closings = new List<DailyClosing>(days.Count);
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var data = new ClosingDayData(
                linesByDay[day].ToList(),
                transactionsByDay[day].ToList(),
                createdByDay[day].ToList(),
                cancelledByDay[day].Count(),
                shifts[day].OrderBy(s => s.CounterShiftId).ToList()
            );

            var closedAt = BusinessDay.EndUtc(day, opening, closing).AddMinutes(random.Next(20, 600));
            if (closedAt > now)
                closedAt = now.AddMinutes(-1);

            var snapshot = DailyClosingSeedSnapshot.Build(day, closedAt, data, weightsByOrder);
            var expected = OrderPricing.RoundToDong(snapshot.Cash.ExpectedCash);
            var counted = data.Shifts.Sum(s => s.CountedCash ?? s.ExpectedCash);
            if (data.Shifts.Count > 0 && (random.Next(100) < ExtraVarianceChancePercent || i == days.Count / 2))
                counted += ExtraVariances[random.Next(ExtraVariances.Length)];

            counted = OrderPricing.RoundToDong(Math.Max(0m, counted));
            var variance = counted - expected;

            closings.Add(
                new DailyClosing
                {
                    BusinessDate = day,
                    Status = DailyClosingStatus.Closed,
                    SnapshotJson = AuditJson.Serialize(snapshot),
                    ExpectedCash = expected,
                    CountedCash = counted,
                    Variance = variance,
                    Note = NoteFor(variance, snapshot.Orders.ProblemOrders),
                    ClosedByUserId = adminUserId,
                    ClosedAt = closedAt,
                }
            );
        }

        db.DailyClosings.AddRange(closings);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Count} daily closings ({Variance} with cash variance); business day {Today} left open.",
            closings.Count,
            closings.Count(c => c.Variance != 0m),
            today
        );
    }

    private static string? NoteFor(decimal variance, int problemOrders)
    {
        var parts = new List<string>(2);
        if (variance < 0m)
            parts.Add("Tiền mặt cuối ngày thiếu so với sổ, đã đối chiếu các ca trong ngày.");
        else if (variance > 0m)
            parts.Add("Tiền mặt cuối ngày thừa so với sổ, đã đối chiếu các ca trong ngày.");

        if (problemOrders > 0)
            parts.Add("Chốt ngày khi còn đơn tồn chưa xử lý, đã ghi nhận.");

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
