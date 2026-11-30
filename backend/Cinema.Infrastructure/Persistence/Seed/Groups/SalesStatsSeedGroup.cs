using Cinema.Application.Interfaces.Infrastructure;
using Cinema.Application.Services.SalesStats;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class SalesStatsSeedGroup : ISeedGroup
{
    private const int ChunkSize = 200;

    private sealed record PaymentTotals(
        int TransactionCount,
        decimal Collected,
        decimal Refunded,
        decimal Fee
    );

    private sealed record ShowtimeRef(int ShowtimeId, DateTime StartTime, ShowtimeKind Kind);

    private sealed record ShowtimeTotals(
        int TicketsSold,
        decimal GrossTicketRevenue,
        decimal DiscountAmount,
        decimal RefundAmount,
        decimal ComboRevenue,
        int CancelledOrders
    );

    private sealed class SalesLine
    {
        public int ShowtimeId { get; init; }
        public int OrderId { get; init; }
        public OrderLineType LineType { get; init; }
        public OrderStatus OrderStatus { get; init; }
        public bool IsExchangeOrder { get; init; }
        public int Quantity { get; init; }
        public int RefundedQuantity { get; init; }
        public decimal LockedUnitPrice { get; init; }
        public decimal PaidAmount { get; init; }
        public decimal RefundedAmount { get; init; }
        public decimal Discount { get; init; }
        public decimal OrderCharged { get; init; }
        public decimal OrderRefunded { get; init; }

        public decimal RefundShare()
        {
            if (OrderStatus == OrderStatus.Confirmed)
                return Math.Min(PaidAmount, RefundedAmount);

            if (OrderCharged <= 0m)
                return 0m;

            var ratio = Math.Min(1m, OrderRefunded / OrderCharged);
            return Math.Min(PaidAmount, OrderPricing.RoundToDong(PaidAmount * ratio));
        }
    }

    public string Name => "sales-stats";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = DateTime.UtcNow;
        var settings = await db.LoadCinemaSettingsOrDefaultAsync(cancellationToken);

        var payment = await SeedPaymentStatsAsync(
            db,
            settings.OpeningTime,
            settings.ClosingTime,
            now,
            cancellationToken
        );
        var showtime = await SeedShowtimeStatsAsync(
            db,
            settings.OpeningTime,
            settings.ClosingTime,
            settings.SalesPaceCustomMarkMinutes,
            now,
            cancellationToken
        );

        context.Logger.LogInformation(
            "Sales stats: payment rows {PaymentRows} (added {PaymentAdded}, updated {PaymentUpdated}, removed {PaymentRemoved}); showtime rows {ShowtimeRows} (added {ShowtimeAdded}, updated {ShowtimeUpdated}).",
            payment.Total,
            payment.Added,
            payment.Updated,
            payment.Removed,
            showtime.Total,
            showtime.Added,
            showtime.Updated
        );
    }

    private static async Task<(int Total, int Added, int Updated, int Removed)> SeedPaymentStatsAsync(
        AppDbContext db,
        TimeOnly? opening,
        TimeOnly? closing,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var completedAt = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t => t.Status == PaymentStatus.Success && t.CompletedAt != null)
            .Select(t => t.CompletedAt!.Value)
            .ToListAsync(cancellationToken);

        var days = completedAt
            .Select(c => BusinessDay.Of(c, opening, closing))
            .Distinct()
            .Order()
            .ToList();

        var expected = new Dictionary<(DateOnly Day, SalesChannel Channel, PaymentMethod Method), PaymentTotals>();
        foreach (var day in days)
        {
            var from = BusinessDay.StartUtc(day, opening, closing);
            var to = BusinessDay.EndUtc(day, opening, closing);

            var rows = await db
                .PaymentTransactions.AsNoTracking()
                .Where(t =>
                    t.Status == PaymentStatus.Success
                    && t.CompletedAt != null
                    && t.CompletedAt >= from
                    && t.CompletedAt < to
                )
                .GroupBy(t => new { t.Order.Channel, t.Method })
                .Select(g => new
                {
                    g.Key.Channel,
                    g.Key.Method,
                    Count = g.Count(),
                    Collected = g.Where(t => t.Type == PaymentTransactionType.Charge)
                        .Sum(t => (decimal?)t.Amount) ?? 0m,
                    Refunded = g.Where(t => t.Type == PaymentTransactionType.Refund)
                        .Sum(t => (decimal?)t.Amount) ?? 0m,
                    Fee = g.Where(t => t.Type == PaymentTransactionType.Charge)
                        .Sum(t => (decimal?)t.GatewayFee) ?? 0m,
                })
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
                expected[(day, row.Channel, row.Method)] = new PaymentTotals(
                    row.Count,
                    row.Collected,
                    row.Refunded,
                    row.Fee
                );
        }

        var existing = await db.PaymentDailyStats.ToDictionaryAsync(
            p => (p.BusinessDate, p.Channel, p.Method),
            p => p,
            cancellationToken
        );

        var added = 0;
        var updated = 0;
        foreach (var (key, totals) in expected)
        {
            if (!existing.TryGetValue((key.Day, key.Channel, key.Method), out var row))
            {
                db.PaymentDailyStats.Add(
                    new PaymentDailyStat
                    {
                        BusinessDate = key.Day,
                        Channel = key.Channel,
                        Method = key.Method,
                        TransactionCount = totals.TransactionCount,
                        CollectedAmount = totals.Collected,
                        RefundedAmount = totals.Refunded,
                        GatewayFee = totals.Fee,
                        UpdatedAt = now,
                    }
                );
                added++;
                continue;
            }

            if (
                row.TransactionCount == totals.TransactionCount
                && row.CollectedAmount == totals.Collected
                && row.RefundedAmount == totals.Refunded
                && row.GatewayFee == totals.Fee
            )
                continue;

            row.TransactionCount = totals.TransactionCount;
            row.CollectedAmount = totals.Collected;
            row.RefundedAmount = totals.Refunded;
            row.GatewayFee = totals.Fee;
            row.UpdatedAt = now;
            updated++;
        }

        var stale = existing
            .Where(e => !expected.ContainsKey((e.Key.BusinessDate, e.Key.Channel, e.Key.Method)))
            .Select(e => e.Value)
            .ToList();
        db.PaymentDailyStats.RemoveRange(stale);

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        return (expected.Count, added, updated, stale.Count);
    }

    private static async Task<(int Total, int Added, int Updated)> SeedShowtimeStatsAsync(
        AppDbContext db,
        TimeOnly? opening,
        TimeOnly? closing,
        int customMarkMinutes,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var horizon = now.AddMinutes(SalesStatsMarks.LookaheadMinutes(customMarkMinutes));

        var withLines = await QualifyingLines(db)
            .Select(l => l.ShowtimeId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);

        var showtimes = await db
            .Showtimes.AsNoTracking()
            .Where(s => s.StartTime <= horizon || withLines.Contains(s.ShowtimeId))
            .OrderBy(s => s.ShowtimeId)
            .Select(s => new ShowtimeRef(s.ShowtimeId, s.StartTime, s.Kind))
            .ToListAsync(cancellationToken);

        var added = 0;
        var updated = 0;
        foreach (var chunk in showtimes.Chunk(ChunkSize))
        {
            var ids = chunk.Select(s => s.ShowtimeId).ToList();

            var sellableByShowtime = await db
                .ShowtimeSeats.AsNoTracking()
                .WhereSellable()
                .Where(ss => ids.Contains(ss.ShowtimeId))
                .GroupBy(ss => ss.ShowtimeId)
                .Select(g => new { ShowtimeId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ShowtimeId, x => x.Count, cancellationToken);
            var linesByShowtime = (await LoadLinesAsync(db, ids, cancellationToken)).ToLookup(l =>
                l.ShowtimeId
            );
            var rentalRevenueByShowtime = await db
                .RoomRentalRevenueEntries.AsNoTracking()
                .Where(e => ids.Contains(e.ShowtimeId))
                .GroupBy(e => e.ShowtimeId)
                .Select(g => new { ShowtimeId = g.Key, Amount = g.Sum(e => e.Amount) })
                .ToDictionaryAsync(x => x.ShowtimeId, x => x.Amount, cancellationToken);
            var membershipConversionByShowtime = await db
                .MembershipRevenueConversions.AsNoTracking()
                .Where(c => ids.Contains(c.ShowtimeId))
                .GroupBy(c => c.ShowtimeId)
                .Select(g => new { ShowtimeId = g.Key, Amount = g.Sum(c => c.Amount) })
                .ToDictionaryAsync(x => x.ShowtimeId, x => x.Amount, cancellationToken);
            var existing = await db
                .ShowtimeDailyStats.Where(s => ids.Contains(s.ShowtimeId))
                .ToDictionaryAsync(s => s.ShowtimeId, s => s, cancellationToken);

            foreach (var showtime in chunk)
            {
                var lines = linesByShowtime[showtime.ShowtimeId].ToList();
                var sellable = sellableByShowtime.GetValueOrDefault(showtime.ShowtimeId);
                var date = BusinessDay.Of(showtime.StartTime, opening, closing);
                var totals = AddMembershipConversion(
                    AddRentalRevenue(
                        Summarize(lines),
                        showtime.Kind,
                        rentalRevenueByShowtime.GetValueOrDefault(showtime.ShowtimeId)
                    ),
                    showtime.Kind,
                    membershipConversionByShowtime.GetValueOrDefault(showtime.ShowtimeId)
                );

                if (!existing.TryGetValue(showtime.ShowtimeId, out var row))
                {
                    db.ShowtimeDailyStats.Add(
                        new ShowtimeDailyStat
                        {
                            ShowtimeId = showtime.ShowtimeId,
                            BusinessDate = date,
                            Kind = showtime.Kind,
                            SellableSeats = sellable,
                            TicketsSold = totals.TicketsSold,
                            GrossTicketRevenue = totals.GrossTicketRevenue,
                            DiscountAmount = totals.DiscountAmount,
                            RefundAmount = totals.RefundAmount,
                            ComboRevenue = totals.ComboRevenue,
                            CancelledOrders = totals.CancelledOrders,
                            UpdatedAt = now,
                        }
                    );
                    added++;
                    continue;
                }

                if (
                    row.BusinessDate == date
                    && row.Kind == showtime.Kind
                    && row.SellableSeats == sellable
                    && row.TicketsSold == totals.TicketsSold
                    && row.GrossTicketRevenue == totals.GrossTicketRevenue
                    && row.DiscountAmount == totals.DiscountAmount
                    && row.RefundAmount == totals.RefundAmount
                    && row.ComboRevenue == totals.ComboRevenue
                    && row.CancelledOrders == totals.CancelledOrders
                )
                    continue;

                row.BusinessDate = date;
                row.Kind = showtime.Kind;
                row.SellableSeats = sellable;
                row.TicketsSold = totals.TicketsSold;
                row.GrossTicketRevenue = totals.GrossTicketRevenue;
                row.DiscountAmount = totals.DiscountAmount;
                row.RefundAmount = totals.RefundAmount;
                row.ComboRevenue = totals.ComboRevenue;
                row.CancelledOrders = totals.CancelledOrders;
                row.UpdatedAt = now;
                updated++;
            }

            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        return (showtimes.Count, added, updated);
    }

    private static IQueryable<OrderLine> QualifyingLines(AppDbContext db) =>
        db.OrderLines.AsNoTracking()
            .ExcludingExchangedOut(db)
            .Where(l =>
                l.ShowtimeId != null
                && (l.LineType == OrderLineType.Ticket || l.LineType == OrderLineType.Combo)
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
            );

    private static async Task<List<SalesLine>> LoadLinesAsync(
        AppDbContext db,
        IReadOnlyCollection<int> showtimeIds,
        CancellationToken cancellationToken
    ) =>
        await QualifyingLines(db)
            .Where(l => showtimeIds.Contains(l.ShowtimeId!.Value))
            .Select(l => new SalesLine
            {
                ShowtimeId = l.ShowtimeId!.Value,
                OrderId = l.OrderId,
                LineType = l.LineType,
                OrderStatus = l.Order.Status,
                IsExchangeOrder = l.Order.Type == OrderType.Exchange,
                Quantity = l.Quantity,
                RefundedQuantity = l.RefundedQuantity,
                LockedUnitPrice = l.LockedUnitPrice,
                PaidAmount = l.PaidAmount,
                RefundedAmount = l.RefundedAmount,
                Discount = l.AdjustmentAllocations.Sum(a => (decimal?)a.Amount) ?? 0m,
                OrderCharged =
                    l.Order.PaymentTransactions.Where(t =>
                            t.Type == PaymentTransactionType.Charge
                            && t.Status == PaymentStatus.Success
                        )
                        .Sum(t => (decimal?)t.Amount) ?? 0m,
                OrderRefunded =
                    l.Order.PaymentTransactions.Where(t =>
                            t.Type == PaymentTransactionType.Refund
                            && t.Status == PaymentStatus.Success
                        )
                        .Sum(t => (decimal?)t.Amount) ?? 0m,
            })
            .ToListAsync(cancellationToken);

    private static ShowtimeTotals Summarize(IReadOnlyList<SalesLine> lines)
    {
        var tickets = lines.Where(l => l.LineType == OrderLineType.Ticket).ToList();
        var combos = lines.Where(l => l.LineType == OrderLineType.Combo).ToList();

        return new ShowtimeTotals(
            tickets
                .Where(l => l.OrderStatus == OrderStatus.Confirmed)
                .Sum(l => Math.Max(0, l.Quantity - l.RefundedQuantity)),
            tickets.Sum(l => l.LockedUnitPrice * l.Quantity),
            tickets.Sum(l => l.Discount),
            tickets.Sum(l => l.RefundShare()),
            combos.Sum(l => Math.Max(0m, l.PaidAmount - l.RefundShare())),
            lines
                .Where(l => l.OrderStatus == OrderStatus.Cancelled && !l.IsExchangeOrder)
                .Select(l => l.OrderId)
                .Distinct()
                .Count()
        );
    }

    private static ShowtimeTotals AddRentalRevenue(
        ShowtimeTotals totals,
        ShowtimeKind kind,
        decimal rentalRevenue
    ) =>
        kind == ShowtimeKind.Private && rentalRevenue > 0m
            ? totals with { GrossTicketRevenue = totals.GrossTicketRevenue + rentalRevenue }
            : totals;

    private static ShowtimeTotals AddMembershipConversion(
        ShowtimeTotals totals,
        ShowtimeKind kind,
        decimal conversion
    ) =>
        kind != ShowtimeKind.Private && conversion > 0m
            ? totals with { GrossTicketRevenue = totals.GrossTicketRevenue + conversion }
            : totals;
}
