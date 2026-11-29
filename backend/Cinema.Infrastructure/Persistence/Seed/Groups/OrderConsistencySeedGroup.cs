using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OrderConsistencySeedGroup : ISeedGroup
{
    private const int MaxLoggedOrders = 20;
    private const int CheckInLeadMinutes = 10;

    public string Name => "order-consistency";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var logger = context.Logger;
        var now = DateTime.UtcNow;

        var paid = await FixPaidAmountsAsync(db, cancellationToken);
        var pickups = await BackfillComboPickupsAsync(db, now, logger, cancellationToken);
        var checkIns = await FixCheckInsAsync(db, cancellationToken);
        await AuditRefundsAsync(db, logger, cancellationToken);

        logger.LogInformation(
            "Order consistency: {Paid} paid amounts fixed, {Pickups} combo pickups backfilled, {CheckIns} check-ins fixed.",
            paid,
            pickups,
            checkIns
        );
    }

    private static async Task<int> FixPaidAmountsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OrderLines.Select(l => new
            {
                Line = l,
                Allocated = l.AdjustmentAllocations.Sum(a => (decimal?)a.Amount) ?? 0m,
            })
            .Where(x => x.Line.PaidAmount != x.Line.LockedUnitPrice * x.Line.Quantity - x.Allocated)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return 0;

        foreach (var row in rows)
        {
            var expected = Math.Max(0m, row.Line.LockedUnitPrice * row.Line.Quantity - row.Allocated);
            row.Line.PaidAmount = expected;
            if (row.Line.RefundedAmount > expected)
                row.Line.RefundedAmount = expected;
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return rows.Count;
    }

    private static async Task<int> BackfillComboPickupsAsync(
        AppDbContext db,
        DateTime now,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Combo
                && l.QuantityFulfilled > 0
                && l.Order.Status == OrderStatus.Confirmed
            )
            .Select(l => new
            {
                l.OrderLineId,
                l.OrderId,
                l.QuantityFulfilled,
                OrderCreatedAt = l.Order.CreatedAt,
                l.Order.OrderCode,
                CreatorUserId = l.Order.CreatedByEmployee != null
                    ? (int?)l.Order.CreatedByEmployee.UserId
                    : null,
                CheckedInAt = db
                    .OrderLines.Where(t => t.OrderId == l.OrderId && t.IsCheckedIn)
                    .Min(t => t.CheckedInAt),
                Picked = db
                    .ComboPickups.Where(p => p.OrderLineId == l.OrderLineId)
                    .Sum(p => (int?)p.Quantity)
                    ?? 0,
            })
            .ToListAsync(cancellationToken);

        var fallbackUserId = await db
            .Employees.AsNoTracking()
            .Where(e => e.IsActive && e.User.IsActive)
            .OrderBy(e => e.User.Email == SeedEmails.Employee ? 0 : 1)
            .ThenBy(e => e.EmployeeId)
            .Select(e => (int?)e.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        fallbackUserId ??= await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        var added = 0;
        foreach (var row in rows)
        {
            if (row.Picked > row.QuantityFulfilled)
            {
                logger.LogWarning(
                    "Order {OrderCode} combo line {OrderLineId}: pickups {Picked} exceed fulfilled {Fulfilled}.",
                    row.OrderCode,
                    row.OrderLineId,
                    row.Picked,
                    row.QuantityFulfilled
                );
                continue;
            }

            var missing = row.QuantityFulfilled - row.Picked;
            if (missing <= 0)
                continue;

            if ((row.CreatorUserId ?? fallbackUserId) is not { } userId)
                continue;

            var pickedAt = row.CheckedInAt ?? row.OrderCreatedAt.AddMinutes(20);
            if (pickedAt > now)
                pickedAt = now;

            db.ComboPickups.Add(
                new ComboPickup
                {
                    OrderId = row.OrderId,
                    OrderLineId = row.OrderLineId,
                    Quantity = missing,
                    PickedUpByUserId = userId,
                    PickedUpAt = pickedAt,
                }
            );
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        return added;
    }

    private static async Task<int> FixCheckInsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var lines = await db
            .OrderLines.Include(l => l.Order)
            .Include(l => l.Showtime)
            .Where(l => l.IsCheckedIn || l.CheckedInAt != null)
            .ToListAsync(cancellationToken);
        var exchangedOut = (
            await db
                .OrderExchanges.AsNoTracking()
                .Select(e => e.OldOrderLineId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        var fixedCount = 0;
        foreach (var line in lines)
        {
            if (!line.IsCheckedIn)
            {
                line.CheckedInAt = null;
                fixedCount++;
                continue;
            }

            if (
                line.Order.Status != OrderStatus.Confirmed
                || exchangedOut.Contains(line.OrderLineId)
                || line.RefundedQuantity >= line.Quantity
            )
            {
                line.IsCheckedIn = false;
                line.CheckedInAt = null;
                fixedCount++;
                continue;
            }

            if (line.CheckedInAt is null && line.Showtime is not null)
            {
                line.CheckedInAt = line.Showtime.StartTime.AddMinutes(-CheckInLeadMinutes);
                fixedCount++;
            }
        }

        if (fixedCount > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        return fixedCount;
    }

    private static async Task AuditRefundsAsync(
        AppDbContext db,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var orders = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Status != OrderStatus.Cancelled
                && (
                    o.Lines.Any(l => l.RefundedAmount > 0m)
                    || o.PaymentTransactions.Any(t =>
                        t.Type == PaymentTransactionType.Refund
                        && t.Status == PaymentStatus.Success
                    )
                )
            )
            .Select(o => new
            {
                o.OrderCode,
                Lines = o.Lines.Sum(l => l.RefundedAmount),
                Transactions = o
                    .PaymentTransactions.Where(t =>
                        t.Type == PaymentTransactionType.Refund
                        && t.Status == PaymentStatus.Success
                    )
                    .Sum(t => (decimal?)t.Amount) ?? 0m,
            })
            .ToListAsync(cancellationToken);

        foreach (var row in orders.Where(o => o.Lines != o.Transactions).Take(MaxLoggedOrders))
            logger.LogWarning(
                "Order {OrderCode}: line RefundedAmount {Lines} differs from successful refund transactions {Transactions}.",
                row.OrderCode,
                row.Lines,
                row.Transactions
            );
    }
}
