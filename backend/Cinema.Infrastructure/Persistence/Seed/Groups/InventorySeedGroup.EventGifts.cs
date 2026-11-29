using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed partial class InventorySeedGroup
{
    private enum GiftRole
    {
        Past,
        Upcoming,
        EarlyAccess,
    }

    private sealed record GiftSeed(string Code, int Quantity, int QuantityPerTicket);

    private static readonly Dictionary<GiftRole, GiftSeed[]> EventGifts = new()
    {
        [GiftRole.Past] = [new("NUOC-SUOI", 60, 1), new("SNACK-KHOAI", 40, 1)],
        [GiftRole.Upcoming] = [new("NUOC-SUOI", 40, 2)],
        [GiftRole.EarlyAccess] = [new("SNACK-KHOAI", 30, 1)],
    };

    private static async Task SeedEventGiftsAsync(
        AppDbContext db,
        IReadOnlyDictionary<string, InventoryItem> byCode,
        List<Move> moves,
        Dictionary<string, decimal> reserved,
        Dictionary<string, decimal> demand,
        DateTime now,
        int? handedByUserId,
        CancellationToken cancellationToken
    )
    {
        var settings = await db
            .ShowtimeEventSettings.AsNoTracking()
            .Select(s => new
            {
                s.ShowtimeId,
                s.Showtime.StartTime,
                s.GeneralSaleStartTime,
            })
            .ToListAsync(cancellationToken);
        if (settings.Count == 0)
            return;

        var gifts = new Dictionary<int, List<(GiftSeed Seed, InventoryItem Item)>>();
        foreach (var setting in settings)
        {
            var role =
                setting.StartTime <= now ? GiftRole.Past
                : setting.GeneralSaleStartTime is not null ? GiftRole.EarlyAccess
                : GiftRole.Upcoming;

            var configured = new List<(GiftSeed Seed, InventoryItem Item)>();
            foreach (var seed in EventGifts[role])
            {
                if (!byCode.TryGetValue(seed.Code, out var item))
                    continue;

                db.ShowtimeEventGifts.Add(
                    new ShowtimeEventGift
                    {
                        ShowtimeId = setting.ShowtimeId,
                        InventoryItemId = item.InventoryItemId,
                        Quantity = seed.Quantity,
                        QuantityPerTicket = seed.QuantityPerTicket,
                    }
                );
                configured.Add((seed, item));
            }

            gifts[setting.ShowtimeId] = configured;
        }

        var showtimeIds = settings.Select(s => s.ShowtimeId).ToList();
        var lines = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Ticket
                && l.ShowtimeId != null
                && showtimeIds.Contains(l.ShowtimeId.Value)
            )
            .OrderBy(l => l.OrderLineId)
            .Select(l => new
            {
                l.OrderLineId,
                l.OrderId,
                ShowtimeId = l.ShowtimeId!.Value,
                l.IsCheckedIn,
                l.CheckedInAt,
                OrderStatus = l.Order.Status,
                OrderCreatedAt = l.Order.CreatedAt,
                l.Order.ExpiresAt,
                l.Order.CancelledAt,
            })
            .ToListAsync(cancellationToken);
        if (lines.Count == 0)
            return;

        var orderIds = lines.Select(l => l.OrderId).Distinct().ToList();
        var paid = (
            await db
                .PaymentTransactions.AsNoTracking()
                .Where(p =>
                    orderIds.Contains(p.OrderId)
                    && p.Type == PaymentTransactionType.Charge
                    && p.Status == PaymentStatus.Success
                )
                .Select(p => new
                {
                    p.OrderId,
                    p.CreatedAt,
                    p.CompletedAt,
                })
                .ToListAsync(cancellationToken)
        )
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.Min(p => p.CompletedAt ?? p.CreatedAt));

        foreach (var line in lines)
        {
            if (!gifts.TryGetValue(line.ShowtimeId, out var configured))
                continue;

            var hasCharge = paid.TryGetValue(line.OrderId, out var chargeAt);
            var paidAt = Min(hasCharge ? chargeAt : line.OrderCreatedAt, now);

            foreach (var (seed, item) in configured)
            {
                var quantity = seed.QuantityPerTicket;
                var reservation = new ShowtimeEventGiftReservation
                {
                    OrderId = line.OrderId,
                    OrderLineId = line.OrderLineId,
                    ShowtimeId = line.ShowtimeId,
                    InventoryItemId = item.InventoryItemId,
                    Quantity = quantity,
                    CreatedAt = line.OrderCreatedAt,
                };

                switch (line.OrderStatus)
                {
                    case OrderStatus.Confirmed:
                        reservation.Status = ResourceHoldStatus.Committed;
                        reservation.ResolvedAt = paidAt;
                        moves.Add(
                            GiftMove(paidAt, item.Code, StockMovementType.Sale, -quantity, reservation)
                        );
                        demand[item.Code] += quantity;

                        if (
                            line.IsCheckedIn
                            && handedByUserId is { } staffUserId
                            && line.CheckedInAt is { } checkedInAt
                        )
                        {
                            reservation.QuantityGiven = quantity;
                            db.ShowtimeEventGiftHandovers.Add(
                                new ShowtimeEventGiftHandover
                                {
                                    Reservation = reservation,
                                    Quantity = quantity,
                                    HandedByUserId = staffUserId,
                                    HandedAt = Min(checkedInAt.AddMinutes(2), now),
                                }
                            );
                        }

                        break;

                    case OrderStatus.Cancelled when hasCharge:
                        var cancelledAt = Min(
                            Max(line.CancelledAt ?? paidAt.AddMinutes(30), paidAt),
                            now
                        );
                        reservation.Status = ResourceHoldStatus.Committed;
                        reservation.ResolvedAt = paidAt;
                        reservation.QuantityReturned = quantity;
                        moves.Add(
                            GiftMove(paidAt, item.Code, StockMovementType.Sale, -quantity, reservation)
                        );
                        moves.Add(
                            GiftMove(
                                cancelledAt,
                                item.Code,
                                StockMovementType.Return,
                                quantity,
                                reservation
                            )
                        );
                        demand[item.Code] += quantity;
                        break;

                    case OrderStatus.Pending:
                        reservation.Status = ResourceHoldStatus.Reserved;
                        reserved[item.Code] += quantity;
                        break;

                    default:
                        reservation.Status = ResourceHoldStatus.Released;
                        reservation.ResolvedAt = line.ExpiresAt ?? line.OrderCreatedAt;
                        break;
                }

                db.ShowtimeEventGiftReservations.Add(reservation);
            }
        }
    }

    private static Move GiftMove(
        DateTime at,
        string code,
        StockMovementType type,
        decimal change,
        ShowtimeEventGiftReservation reservation
    ) =>
        new()
        {
            At = at,
            Code = code,
            Type = type,
            Change = change,
            RefType = StockReferenceTypes.EventGiftReservation,
            ResolveRefId = () => reservation.ShowtimeEventGiftReservationId,
        };
}
