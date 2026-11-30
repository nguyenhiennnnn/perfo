using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class LedgerAdjustmentSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260402;
    private const int MaxRefunds = 8;
    private const int MaxCancellations = 4;
    private const int MaxExchanges = 4;
    private const int MaxFallback = 2;

    public string Name => "ledger-adjustments";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        if (await db.LedgerAdjustments.AnyAsync(cancellationToken))
            return;

        var closedRows = await db
            .DailyClosings.AsNoTracking()
            .Where(c => c.Status == DailyClosingStatus.Closed && c.ClosedAt != null)
            .Select(c => new { c.BusinessDate, c.ClosedAt })
            .ToListAsync(cancellationToken);
        if (closedRows.Count == 0)
            return;

        var cinema = await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var adminId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var managerId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Manager && u.IsActive)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        var ctx = new Ctx(
            closedRows.ToDictionary(c => c.BusinessDate, c => c.ClosedAt!.Value),
            cinema?.OpeningTime,
            cinema?.ClosingTime,
            DateTime.UtcNow
        );
        var random = new Random(RandomSeed);

        var refunds = await BuildRefundsAsync(db, ctx, random, cancellationToken);
        var cancellations = await BuildCancellationsAsync(db, ctx, random, cancellationToken);
        var exchanges = await BuildExchangesAsync(db, ctx, random, cancellationToken);
        var manual = await BuildManualAsync(db, ctx, random, adminId, managerId, cancellationToken);
        var recognition = await BuildRevenueRecognitionAsync(db, ctx, random, cancellationToken);

        var adjustments = refunds
            .Concat(cancellations)
            .Concat(exchanges)
            .Concat(manual)
            .Concat(recognition)
            .ToList();
        if (adjustments.Count == 0)
            return;

        db.LedgerAdjustments.AddRange(adjustments);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Count} ledger adjustments (refund {Refund}, cancellation {Cancellation}, showtime change {Exchange}, manual {Manual}, revenue recognition {Recognition}).",
            adjustments.Count,
            refunds.Count,
            cancellations.Count,
            exchanges.Count,
            manual.Count,
            recognition.Count
        );
    }

    private static async Task<List<LedgerAdjustment>> BuildRefundsAsync(
        AppDbContext db,
        Ctx ctx,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var refundRows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Refund
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.Order.Status != OrderStatus.Expired
            )
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.OrderId,
                t.Amount,
                t.CompletedAt,
                t.Order.OrderCode,
                OrderCreatedAt = t.Order.CreatedAt,
            })
            .ToListAsync(cancellationToken);
        if (refundRows.Count == 0)
            return [];

        var orderIds = refundRows.Select(r => r.OrderId).Distinct().ToList();
        var lines = await LoadLinesAsync(db, orderIds, cancellationToken);
        var paidAt = await LoadPaidAtAsync(db, orderIds, cancellationToken);

        var candidates = new List<Candidate>();
        foreach (var refund in refundRows)
        {
            if (!lines.TryGetValue(refund.OrderId, out var orderLines) || orderLines.Count == 0)
                continue;

            var paid = orderLines.Select(l => l.PaidAmount).ToList();
            var total = paid.Sum();
            if (total <= 0m)
                continue;

            var shares = OrderPricing.AllocateProportionally(Math.Min(refund.Amount, total), paid);
            var firstPaid = paidAt.GetValueOrDefault(refund.OrderId) ?? refund.OrderCreatedAt;
            var byDate = new Dictionary<DateOnly, RefundTotals>();
            for (var i = 0; i < orderLines.Count; i++)
            {
                if (shares[i] == 0m)
                    continue;

                var line = orderLines[i];
                var date = BusinessDay.Of(line.StartTime ?? firstPaid, ctx.Opening, ctx.Closing);
                if (!byDate.TryGetValue(date, out var totals))
                    byDate[date] = totals = new RefundTotals();

                switch (line.LineType)
                {
                    case OrderLineType.Combo:
                        totals.Combo += shares[i];
                        break;
                    case OrderLineType.GiftCard:
                        totals.GiftCard += shares[i];
                        break;
                    default:
                        totals.Ticket += shares[i];
                        break;
                }

                if (line.ShowtimeId is not null)
                    totals.ShowtimeRefund += shares[i];
            }

            var items = new List<LedgerAdjustment>();
            var organic = true;
            foreach (var (date, totals) in byDate.OrderBy(e => e.Key))
            {
                var post = Post(ctx, date, refund.CompletedAt!.Value, random);
                if (post is null)
                    continue;

                organic &= post.Value.Organic;
                items.Add(
                    new LedgerAdjustment
                    {
                        PostingDate = post.Value.Posting,
                        OriginalDate = date,
                        Type = LedgerAdjustmentType.Refund,
                        TicketRevenueDelta = -totals.Ticket,
                        ComboRevenueDelta = -totals.Combo,
                        GiftCardSoldDelta = -totals.GiftCard,
                        RefundAmountDelta = totals.ShowtimeRefund,
                        Reason = string.Format(
                            Messages.Ledger_Reason_RefundAfterClose,
                            refund.OrderCode,
                            refund.PaymentTransactionId
                        ),
                        CreatedAt = post.Value.CreatedAt,
                        OrderId = refund.OrderId,
                        PaymentTransactionId = refund.PaymentTransactionId,
                        SourceKey = $"refund:{refund.PaymentTransactionId}",
                    }
                );
            }

            if (items.Count > 0)
                candidates.Add(new Candidate(items, organic, refund.CompletedAt!.Value));
        }

        return Choose(candidates, MaxRefunds);
    }

    private static async Task<List<LedgerAdjustment>> BuildCancellationsAsync(
        AppDbContext db,
        Ctx ctx,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var cancelledRows = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Status == OrderStatus.Cancelled
                && o.CancelledAt != null
                && o.PaymentTransactions.Any(p =>
                    p.Type == PaymentTransactionType.Charge && p.Status == PaymentStatus.Success
                )
            )
            .Select(o => new
            {
                o.OrderId,
                o.OrderCode,
                o.CreatedAt,
                o.CancelledAt,
            })
            .ToListAsync(cancellationToken);
        if (cancelledRows.Count == 0)
            return [];

        var orderIds = cancelledRows.Select(o => o.OrderId).ToList();
        var lines = await LoadLinesAsync(db, orderIds, cancellationToken);
        var paidAt = await LoadPaidAtAsync(db, orderIds, cancellationToken);

        var candidates = new List<Candidate>();
        foreach (var order in cancelledRows)
        {
            if (!lines.TryGetValue(order.OrderId, out var orderLines))
                continue;

            var firstPaid = paidAt.GetValueOrDefault(order.OrderId) ?? order.CreatedAt;
            var showtimeDays = orderLines
                .Where(l => l.ShowtimeId is not null)
                .GroupBy(l => BusinessDay.Of(l.StartTime ?? firstPaid, ctx.Opening, ctx.Closing))
                .ToDictionary(g => g.Key, g => g.Select(l => l.ShowtimeId).Distinct().Count());

            var items = new List<LedgerAdjustment>();
            var organic = true;
            foreach (var (date, count) in showtimeDays.OrderBy(e => e.Key))
            {
                var post = Post(ctx, date, order.CancelledAt!.Value, random);
                if (post is null)
                    continue;

                organic &= post.Value.Organic;
                items.Add(
                    new LedgerAdjustment
                    {
                        PostingDate = post.Value.Posting,
                        OriginalDate = date,
                        Type = LedgerAdjustmentType.Cancellation,
                        CancelledOrdersDelta = count,
                        Reason = string.Format(Messages.Ledger_Reason_CancelAfterClose, order.OrderCode),
                        CreatedAt = post.Value.CreatedAt,
                        OrderId = order.OrderId,
                        SourceKey = $"cancel:{order.OrderId}",
                    }
                );
            }

            if (items.Count > 0)
                candidates.Add(new Candidate(items, organic, order.CancelledAt!.Value));
        }

        return Choose(candidates, MaxCancellations);
    }

    private static async Task<List<LedgerAdjustment>> BuildExchangesAsync(
        AppDbContext db,
        Ctx ctx,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OrderExchanges.AsNoTracking()
            .Select(e => new
            {
                ExchangeOrderId = e.NewOrderLine.OrderId,
                e.OrderId,
                e.ExchangedAt,
                OldStart = e.OldShowtime.StartTime,
                NewStart = e.NewShowtime.StartTime,
                OldPaid = e.OldOrderLine.PaidAmount,
                OldDiscount = e.OldOrderLine.AdjustmentAllocations.Sum(a => (decimal?)a.Amount) ?? 0m,
                NewPaid = e.NewOrderLine.PaidAmount,
                OrderCode = e.Order.OrderCode,
            })
            .ToListAsync(cancellationToken);

        var candidates = new List<Candidate>();
        foreach (var group in rows.GroupBy(r => r.ExchangeOrderId))
        {
            var byDate = new Dictionary<DateOnly, ExchangeTotals>();
            foreach (var row in group)
            {
                var oldDate = BusinessDay.Of(row.OldStart, ctx.Opening, ctx.Closing);
                var newDate = BusinessDay.Of(row.NewStart, ctx.Opening, ctx.Closing);
                if (!byDate.TryGetValue(oldDate, out var oldTotals))
                    byDate[oldDate] = oldTotals = new ExchangeTotals();
                oldTotals.Ticket -= row.OldPaid;
                oldTotals.Discount -= row.OldDiscount;
                if (!byDate.TryGetValue(newDate, out var newTotals))
                    byDate[newDate] = newTotals = new ExchangeTotals();
                newTotals.Ticket += row.NewPaid;
            }

            var first = group.First();
            var exchangedAt = group.Max(r => r.ExchangedAt);
            var items = new List<LedgerAdjustment>();
            var organic = true;
            foreach (var (date, totals) in byDate.OrderBy(e => e.Key))
            {
                if (totals.Ticket == 0m && totals.Discount == 0m)
                    continue;

                var post = Post(ctx, date, exchangedAt, random);
                if (post is null)
                    continue;

                organic &= post.Value.Organic;
                items.Add(
                    new LedgerAdjustment
                    {
                        PostingDate = post.Value.Posting,
                        OriginalDate = date,
                        Type = LedgerAdjustmentType.ShowtimeChange,
                        TicketRevenueDelta = totals.Ticket,
                        DiscountDelta = totals.Discount,
                        Reason = string.Format(Messages.Ledger_Reason_ExchangeAfterClose, first.OrderCode),
                        CreatedAt = post.Value.CreatedAt,
                        OrderId = first.OrderId,
                        SourceKey = $"exchange:{group.Key}",
                    }
                );
            }

            if (items.Count > 0)
                candidates.Add(new Candidate(items, organic, exchangedAt));
        }

        return Choose(candidates, MaxExchanges);
    }

    private static async Task<List<LedgerAdjustment>> BuildManualAsync(
        AppDbContext db,
        Ctx ctx,
        Random random,
        int? adminId,
        int? managerId,
        CancellationToken cancellationToken
    )
    {
        var days = ctx.ClosedAt.Keys.OrderBy(d => d).ToList();
        DateOnly DayAt(int fromEnd) => days[Math.Max(0, days.Count - 1 - fromEnd)];

        var references = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Charge
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.Order.Status == OrderStatus.Confirmed
            )
            .OrderByDescending(t => t.CompletedAt)
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.OrderId,
                t.CompletedAt,
            })
            .Take(60)
            .ToListAsync(cancellationToken);
        var closedReferences = references
            .Where(r => ctx.ClosedAt.ContainsKey(BusinessDay.Of(r.CompletedAt!.Value, ctx.Opening, ctx.Closing)))
            .ToList();
        var first = closedReferences.Count > 0 ? closedReferences[0] : references.FirstOrDefault();
        var second = closedReferences.Skip(1).FirstOrDefault(r => first is null || r.OrderId != first.OrderId);
        var firstDate = first is not null
            && ctx.ClosedAt.ContainsKey(BusinessDay.Of(first.CompletedAt!.Value, ctx.Opening, ctx.Closing))
            ? BusinessDay.Of(first.CompletedAt!.Value, ctx.Opening, ctx.Closing)
            : DayAt(1);

        var creators = new[] { adminId, managerId ?? adminId };
        var specs = new List<ManualSpec>
        {
            new(
                firstDate,
                "Điều chỉnh giảm doanh thu vé: đơn thiếu khoản giảm giá tại quầy, đã đối chiếu biên lai.",
                TicketRevenueDelta: -30_000m,
                OrderId: first?.OrderId,
                PaymentTransactionId: first?.PaymentTransactionId
            ),
            new(
                DayAt(2),
                "Ghi nhận bổ sung thẻ quà tặng bán tại quầy bị sót khi chốt ngày.",
                GiftCardSoldDelta: 200_000m
            ),
            new(
                DayAt(3),
                "Điều chỉnh khoản giảm giá áp sai mã khuyến mãi, đã được quản lý duyệt.",
                DiscountDelta: 20_000m,
                OrderId: second?.OrderId
            ),
            new(
                DayAt(4),
                "Đơn hủy bị tính trùng khi chốt ngày, hoàn lại số liệu.",
                RefundAmountDelta: -150_000m,
                CancelledOrdersDelta: -1
            ),
            new(
                DayAt(5),
                "Điều chỉnh doanh thu combo do nhập nhầm đơn bán tại quầy.",
                ComboRevenueDelta: 45_000m
            ),
        };

        var result = new List<LedgerAdjustment>();
        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (!ctx.ClosedAt.TryGetValue(spec.OriginalDate, out var closedAt))
                continue;

            var post = Post(ctx, spec.OriginalDate, closedAt.AddMinutes(random.Next(60, 1_500)), random);
            if (post is null)
                continue;

            result.Add(
                new LedgerAdjustment
                {
                    PostingDate = post.Value.Posting,
                    OriginalDate = spec.OriginalDate,
                    Type = LedgerAdjustmentType.Manual,
                    TicketRevenueDelta = spec.TicketRevenueDelta,
                    ComboRevenueDelta = spec.ComboRevenueDelta,
                    GiftCardSoldDelta = spec.GiftCardSoldDelta,
                    DiscountDelta = spec.DiscountDelta,
                    RefundAmountDelta = spec.RefundAmountDelta,
                    CancelledOrdersDelta = spec.CancelledOrdersDelta,
                    Reason = spec.Reason,
                    CreatedByUserId = creators[i % creators.Length],
                    CreatedAt = post.Value.CreatedAt,
                    OrderId = spec.OrderId,
                    PaymentTransactionId = spec.PaymentTransactionId,
                }
            );
        }

        return result;
    }

    private static async Task<List<LedgerAdjustment>> BuildRevenueRecognitionAsync(
        AppDbContext db,
        Ctx ctx,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var entries = await db
            .RoomRentalRevenueEntries.AsNoTracking()
            .OrderBy(e => e.RoomRentalRequestId)
            .Select(e => new
            {
                e.RoomRentalRequestId,
                e.BusinessDate,
                e.Amount,
                e.Request.RequestCode,
            })
            .ToListAsync(cancellationToken);

        var result = new List<LedgerAdjustment>();
        foreach (var entry in entries)
        {
            if (!ctx.ClosedAt.TryGetValue(entry.BusinessDate, out var closedAt))
                continue;

            var post = Post(ctx, entry.BusinessDate, closedAt.AddMinutes(random.Next(30, 900)), random);
            if (post is null)
                continue;

            result.Add(
                new LedgerAdjustment
                {
                    PostingDate = post.Value.Posting,
                    OriginalDate = entry.BusinessDate,
                    Type = LedgerAdjustmentType.RevenueRecognition,
                    TicketRevenueDelta = entry.Amount,
                    Reason = string.Format(Messages.RoomRental_RevenueLedgerReason, entry.RequestCode),
                    CreatedAt = post.Value.CreatedAt,
                    SourceKey = $"room-rental-revenue:{entry.RoomRentalRequestId}",
                }
            );
        }

        return result;
    }

    private static async Task<Dictionary<int, List<LineRow>>> LoadLinesAsync(
        AppDbContext db,
        List<int> orderIds,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OrderLines.AsNoTracking()
            .Where(l => orderIds.Contains(l.OrderId))
            .Where(l =>
                (
                    l.ShowtimeId != null
                    && (l.LineType == OrderLineType.Ticket || l.LineType == OrderLineType.Combo)
                    && l.Showtime!.Kind == ShowtimeKind.Regular
                )
                || (
                    l.ShowtimeId == null
                    && (
                        l.LineType == OrderLineType.Combo
                        || l.LineType == OrderLineType.GiftCard
                        || (l.LineType == OrderLineType.Fee && l.Order.Type == OrderType.Supplement)
                    )
                )
            )
            .OrderBy(l => l.PaidAmount)
            .ThenBy(l => l.OrderLineId)
            .Select(l => new
            {
                l.OrderId,
                l.LineType,
                l.ShowtimeId,
                StartTime = l.Showtime != null ? (DateTime?)l.Showtime.StartTime : null,
                l.PaidAmount,
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.OrderId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(r => new LineRow(r.LineType, r.ShowtimeId, r.StartTime, r.PaidAmount)).ToList()
            );
    }

    private static async Task<Dictionary<int, DateTime?>> LoadPaidAtAsync(
        AppDbContext db,
        List<int> orderIds,
        CancellationToken cancellationToken
    ) =>
        await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                orderIds.Contains(t.OrderId)
                && t.Type == PaymentTransactionType.Charge
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
            )
            .GroupBy(t => t.OrderId)
            .Select(g => new { OrderId = g.Key, PaidAt = g.Min(t => t.CompletedAt) })
            .ToDictionaryAsync(x => x.OrderId, x => x.PaidAt, cancellationToken);

    private static (DateTime CreatedAt, DateOnly Posting, bool Organic)? Post(
        Ctx ctx,
        DateOnly original,
        DateTime preferred,
        Random random
    )
    {
        if (!ctx.ClosedAt.TryGetValue(original, out var closedAt))
            return null;

        var organic = preferred > closedAt;
        var at = organic ? preferred : closedAt.AddMinutes(random.Next(5, 240));
        var cap = ctx.Now.AddSeconds(-30);
        if (at > cap)
            at = cap;

        var posting = BusinessDay.Of(at, ctx.Opening, ctx.Closing);
        return posting > original ? (at, posting, organic) : null;
    }

    private static List<LedgerAdjustment> Choose(List<Candidate> candidates, int max)
    {
        var organic = candidates.Where(c => c.Organic).OrderByDescending(c => c.Preferred).Take(max).ToList();
        var chosen = organic.Count > 0
            ? organic
            : candidates.OrderByDescending(c => c.Preferred).Take(MaxFallback).ToList();
        return [.. chosen.SelectMany(c => c.Items)];
    }

    private sealed record Ctx(
        Dictionary<DateOnly, DateTime> ClosedAt,
        TimeOnly? Opening,
        TimeOnly? Closing,
        DateTime Now
    );

    private sealed record LineRow(OrderLineType LineType, int? ShowtimeId, DateTime? StartTime, decimal PaidAmount);

    private sealed record Candidate(List<LedgerAdjustment> Items, bool Organic, DateTime Preferred);

    private sealed record ManualSpec(
        DateOnly OriginalDate,
        string Reason,
        decimal TicketRevenueDelta = 0m,
        decimal ComboRevenueDelta = 0m,
        decimal GiftCardSoldDelta = 0m,
        decimal DiscountDelta = 0m,
        decimal RefundAmountDelta = 0m,
        int CancelledOrdersDelta = 0,
        int? OrderId = null,
        int? PaymentTransactionId = null
    );

    private sealed class RefundTotals
    {
        public decimal Ticket { get; set; }
        public decimal Combo { get; set; }
        public decimal GiftCard { get; set; }
        public decimal ShowtimeRefund { get; set; }
    }

    private sealed class ExchangeTotals
    {
        public decimal Ticket { get; set; }
        public decimal Discount { get; set; }
    }
}
