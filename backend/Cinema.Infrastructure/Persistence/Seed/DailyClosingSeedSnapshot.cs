using Cinema.Application.DTOs.DailyClosings;
using Cinema.Application.Utils;
using Cinema.Domain.Enums;

namespace Cinema.Infrastructure.Persistence.Seed;

internal enum ClosingRevenueKind
{
    Ticket,
    Combo,
    GiftCard,
}

internal sealed record ClosingOrder(
    int OrderId,
    OrderType Type,
    SalesChannel Channel,
    OrderStatus Status,
    DateTime CreatedAt,
    DateTime? CancelledAt,
    decimal Charged,
    decimal Refunded,
    decimal RefundedOrPending,
    DateTime? FirstPaidAt
);

internal sealed record ClosingLine(
    int OrderId,
    SalesChannel Channel,
    ClosingRevenueKind Kind,
    decimal Net,
    decimal Tier,
    decimal Promotion,
    decimal Other,
    decimal TicketRefund
);

internal sealed record ClosingTransaction(
    int OrderId,
    SalesChannel Channel,
    PaymentMethod Method,
    PaymentTransactionType Type,
    decimal Amount
);

internal sealed record ClosingShift(
    int CounterShiftId,
    string EmployeeName,
    CounterShiftStatus Status,
    decimal OpeningCash,
    decimal ExpectedCash,
    decimal? CountedCash,
    decimal? Variance,
    decimal Collected,
    decimal Refunded,
    decimal ChangeGiven
);

internal sealed record ClosingDayData(
    IReadOnlyList<ClosingLine> Lines,
    IReadOnlyList<ClosingTransaction> Transactions,
    IReadOnlyList<ClosingOrder> CreatedOrders,
    int CancelledOrders,
    IReadOnlyList<ClosingShift> Shifts
);

internal static class DailyClosingSeedSnapshot
{
    public static DailyClosingSnapshot Build(
        DateOnly day,
        DateTime generatedAt,
        ClosingDayData data,
        IReadOnlyDictionary<int, List<(PaymentMethod Method, decimal Weight)>> weightsByOrder
    )
    {
        var ticket = data.Lines.Where(l => l.Kind == ClosingRevenueKind.Ticket).Sum(l => l.Net);
        var combo = data.Lines.Where(l => l.Kind == ClosingRevenueKind.Combo).Sum(l => l.Net);
        var giftCardSold = data.Lines.Where(l => l.Kind == ClosingRevenueKind.GiftCard).Sum(l => l.Net);
        var giftCardUsed = data
            .Transactions.Where(t =>
                t.Method == PaymentMethod.GiftCard && t.Type == PaymentTransactionType.Charge
            )
            .Sum(t => t.Amount);
        var revenue = new DailyClosingRevenueDto(ticket, combo, ticket + combo, giftCardSold, giftCardUsed);

        var tier = data.Lines.Sum(l => l.Tier);
        var promotion = data.Lines.Sum(l => l.Promotion);
        var other = data.Lines.Sum(l => l.Other);
        var discounts = new DailyClosingDiscountDto(tier, promotion, other, tier + promotion + other);

        var refunds = new DailyClosingRefundDto(
            data.Transactions.Where(t => t.Type == PaymentTransactionType.Refund).Sum(t => t.Amount),
            data.Lines.Sum(l => l.TicketRefund),
            data.CancelledOrders
        );

        var methods = BuildMethods(data, weightsByOrder);

        var orders = new DailyClosingOrderDto(
            data.CreatedOrders.Count(o => o.Status == OrderStatus.Pending),
            data.CreatedOrders.Count(o =>
                (o.Status == OrderStatus.Pending || o.Status == OrderStatus.Expired)
                && o.Charged > o.RefundedOrPending
            )
        );

        var cash = new DailyClosingCashDto(
            data.Shifts.Count,
            data.Shifts.Count(s => s.Status == CounterShiftStatus.Open),
            data.Shifts.Sum(s => s.OpeningCash),
            data.Shifts.Sum(s => s.Collected),
            data.Shifts.Sum(s => s.Refunded),
            data.Shifts.Sum(s => s.ChangeGiven),
            data.Shifts.Sum(s => s.ExpectedCash),
            data.Shifts.Select(s => new DailyClosingShiftDto(
                    s.CounterShiftId,
                    s.EmployeeName,
                    s.Status.ToString(),
                    s.OpeningCash,
                    s.ExpectedCash,
                    s.CountedCash,
                    s.Variance
                ))
                .ToList()
        );

        return new DailyClosingSnapshot(
            day,
            generatedAt,
            revenue,
            discounts,
            refunds,
            methods,
            orders,
            cash,
            []
        );
    }

    private sealed class Bucket
    {
        public decimal Ticket { get; set; }
        public decimal Combo { get; set; }
        public decimal GiftCard { get; set; }
        public decimal Collected { get; set; }
        public decimal Refunded { get; set; }
        public int Count { get; set; }
    }

    private static List<DailyClosingMethodDto> BuildMethods(
        ClosingDayData data,
        IReadOnlyDictionary<int, List<(PaymentMethod Method, decimal Weight)>> weightsByOrder
    )
    {
        var buckets = new Dictionary<(SalesChannel Channel, PaymentMethod? Method), Bucket>();
        Bucket BucketOf(SalesChannel channel, PaymentMethod? method)
        {
            if (!buckets.TryGetValue((channel, method), out var bucket))
                buckets[(channel, method)] = bucket = new Bucket();
            return bucket;
        }

        foreach (var group in data.Lines.GroupBy(l => (l.OrderId, l.Channel, l.Kind)))
        {
            var amount = group.Sum(l => l.Net);
            if (amount == 0m)
                continue;

            var weights = weightsByOrder.GetValueOrDefault(group.Key.OrderId) ?? [];
            if (weights.Count == 0)
            {
                Add(BucketOf(group.Key.Channel, null), group.Key.Kind, amount);
                continue;
            }

            var shares = Spread(amount, weights.Select(w => w.Weight).ToList());
            for (var i = 0; i < weights.Count; i++)
                Add(BucketOf(group.Key.Channel, weights[i].Method), group.Key.Kind, shares[i]);
        }

        foreach (var t in data.Transactions)
        {
            var bucket = BucketOf(t.Channel, t.Method);
            bucket.Count++;
            if (t.Type == PaymentTransactionType.Charge)
                bucket.Collected += t.Amount;
            else
                bucket.Refunded += t.Amount;
        }

        return buckets
            .OrderBy(e => e.Key.Channel)
            .ThenBy(e => e.Key.Method is null)
            .ThenBy(e => e.Key.Method)
            .Select(e => new DailyClosingMethodDto(
                e.Key.Channel.ToString(),
                e.Key.Method?.ToString(),
                e.Value.Ticket,
                e.Value.Combo,
                e.Value.GiftCard,
                e.Value.Collected,
                e.Value.Refunded,
                e.Value.Count
            ))
            .ToList();
    }

    public static List<(PaymentMethod Method, decimal Weight)> MethodWeights(
        IReadOnlyList<ClosingTransaction> rows
    )
    {
        List<(PaymentMethod Method, decimal Weight)> Weigh(
            Func<IGrouping<PaymentMethod, ClosingTransaction>, decimal> weight
        ) =>
            rows.GroupBy(r => r.Method)
                .Select(g => (Method: g.Key, Weight: weight(g)))
                .Where(x => x.Weight > 0m)
                .OrderBy(x => x.Weight)
                .ThenBy(x => x.Method)
                .ToList();

        var net = Weigh(g =>
            g.Where(r => r.Type == PaymentTransactionType.Charge).Sum(r => r.Amount)
            - g.Where(r => r.Type == PaymentTransactionType.Refund).Sum(r => r.Amount)
        );
        return net.Count > 0
            ? net
            : Weigh(g => g.Where(r => r.Type == PaymentTransactionType.Charge).Sum(r => r.Amount));
    }

    private static void Add(Bucket bucket, ClosingRevenueKind kind, decimal amount)
    {
        switch (kind)
        {
            case ClosingRevenueKind.Ticket:
                bucket.Ticket += amount;
                break;
            case ClosingRevenueKind.Combo:
                bucket.Combo += amount;
                break;
            default:
                bucket.GiftCard += amount;
                break;
        }
    }

    private static decimal[] Spread(decimal amount, IReadOnlyList<decimal> weights)
    {
        var shares = new decimal[weights.Count];
        var total = weights.Sum();
        if (total <= 0m)
            return shares;

        var largest = 0;
        for (var i = 0; i < weights.Count; i++)
        {
            shares[i] = Math.Floor(amount * weights[i] / total);
            if (weights[i] > weights[largest])
                largest = i;
        }

        shares[largest] += amount - shares.Sum();
        return shares;
    }

    public static decimal RefundShare(
        OrderStatus status,
        decimal paid,
        decimal refunded,
        decimal orderCharged,
        decimal orderRefunded
    )
    {
        if (status == OrderStatus.Confirmed)
            return Math.Min(paid, refunded);

        if (orderCharged <= 0m)
            return 0m;

        var ratio = Math.Min(1m, orderRefunded / orderCharged);
        return Math.Min(paid, OrderPricing.RoundToDong(paid * ratio));
    }
}
