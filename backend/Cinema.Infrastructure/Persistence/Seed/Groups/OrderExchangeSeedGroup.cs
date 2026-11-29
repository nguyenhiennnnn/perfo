using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OrderExchangeSeedGroup : ISeedGroup
{
    private const int MaxPairAttempts = 40;

    private sealed record ShowtimeRow(
        int ShowtimeId,
        int MovieId,
        DateTime StartTime,
        DateTime EndTime,
        string? ScreenType
    );

    private sealed record Pair(SeedSeatAllocation Old, SeedSeatAllocation New);

    public string Name => "orders-exchange";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        await SeedExchangeAsync(
            c,
            OrderSeedCodes.ExchangeOriginalEqual,
            OrderSeedCodes.ExchangeEqual,
            SeedEmails.Customer4,
            2,
            upgrade: false
        );
        await SeedExchangeAsync(
            c,
            OrderSeedCodes.ExchangeOriginalUpgrade,
            OrderSeedCodes.ExchangeUpgrade,
            SeedEmails.Customer3,
            2,
            upgrade: true
        );
    }

    private static async Task SeedExchangeAsync(
        OrderSeedContext c,
        string originalCode,
        string exchangeCode,
        string buyerEmail,
        int seats,
        bool upgrade
    )
    {
        if (await c.ExistsAsync(originalCode) || await c.ExistsAsync(exchangeCode))
            return;

        if (!c.Buyers.TryGetValue(buyerEmail, out var buyer))
        {
            c.Logger.LogWarning(
                "Skip seeding exchange {OrderCode}: customer {Email} not found.",
                exchangeCode,
                buyerEmail
            );
            return;
        }

        var pair = await FindPairAsync(c, seats, upgrade);
        if (pair is null)
        {
            c.Logger.LogWarning(
                "Skip seeding exchange {OrderCode}: no suitable showtime pair of the same movie.",
                exchangeCode
            );
            return;
        }

        var db = c.Db;
        var originalCreatedAt = c.Now.AddHours(-20);
        var original = OrderSeedKit.NewOrder(
            originalCode,
            OrderType.Ticket,
            SalesChannel.Online,
            originalCreatedAt,
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        var oldTickets = OrderSeedKit.AddTickets(original, pair.Old);
        OrderSeedKit.FinalizeAmounts(original);
        var originalPaidAt = originalCreatedAt.AddMinutes(3);
        OrderSeedKit.AddGatewayCharge(
            original,
            PaymentMethod.VNPay,
            original.FinalAmount,
            originalPaidAt
        );
        original.Status = OrderStatus.Confirmed;

        var exchangeCreatedAt = c.Now.AddHours(-5);
        var exchange = OrderSeedKit.NewOrder(
            exchangeCode,
            OrderType.Exchange,
            SalesChannel.Online,
            exchangeCreatedAt,
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        exchange.OriginalOrder = original;
        if (exchange.ExpiresAt > pair.New.Showtime.StartTime)
            exchange.ExpiresAt = pair.New.Showtime.StartTime;

        var newLines = new List<OrderLine>(seats);
        for (var i = 0; i < seats; i++)
        {
            var seat = pair.New.Seats[i];
            var price = OrderPricing.RoundToDong(seat.Price);
            var line = new OrderLine
            {
                LineType = OrderLineType.Ticket,
                ShowtimeId = pair.New.Showtime.ShowtimeId,
                ShowtimeSeatId = seat.ShowtimeSeatId,
                Quantity = 1,
                UnitListPrice = price,
                LockedUnitPrice = price,
                PaidAmount = price,
                ExchangeFromLine = oldTickets[i].Line,
                QrCode = CodeGenerator.GenerateTicketQrPayload(
                    exchangeCode,
                    seat.Seat.SeatRow,
                    seat.Seat.SeatNumber
                ),
            };
            exchange.Lines.Add(line);
            newLines.Add(line);
            seat.Status = ShowtimeSeatStatus.Booked;
            seat.HeldByUserId = null;
            seat.HeldByOrderId = null;
            seat.HeldUntil = null;
        }

        var oldAmount = oldTickets.Sum(t => t.Line.PaidAmount);
        var newAmount = newLines.Sum(l => l.PaidAmount);
        var amountDue = Math.Max(OrderPricing.RoundToDong(newAmount - oldAmount), 0m);
        exchange.TotalAmount = newAmount;
        exchange.FinalAmount = amountDue;
        exchange.DiscountAmount = newAmount - amountDue;

        var chargeAt = exchangeCreatedAt.AddMinutes(3);
        var exchangedAt = chargeAt;
        if (amountDue > 0m)
        {
            OrderSeedKit.AddGatewayCharge(exchange, PaymentMethod.VNPay, amountDue, chargeAt);
            exchangedAt = chargeAt.AddMinutes(1);
        }

        exchange.Status = OrderStatus.Confirmed;

        await OrderSeedKit.ApplyLoyaltyAsync(
            db,
            original,
            originalPaidAt,
            c.Now,
            c.Settings.PointsPerAmount,
            [],
            c.Token
        );

        db.Orders.Add(original);
        db.Orders.Add(exchange);
        for (var i = 0; i < seats; i++)
            db.OrderExchanges.Add(
                new OrderExchange
                {
                    Order = original,
                    ExchangeNumber = 1,
                    OldOrderLine = oldTickets[i].Line,
                    NewOrderLine = newLines[i],
                    OldShowtimeId = pair.Old.Showtime.ShowtimeId,
                    NewShowtimeId = pair.New.Showtime.ShowtimeId,
                    PriceDifference = OrderPricing.RoundToDong(
                        newLines[i].PaidAmount - oldTickets[i].Line.PaidAmount
                    ),
                    ExchangedAt = exchangedAt,
                    PerformedByUserId = buyer.UserId,
                }
            );

        await db.SaveChangesAsync(c.Token);
        db.ChangeTracker.Clear();
        c.Logger.LogInformation(
            "Seeded exchange {ExchangeCode} of order {OrderCode}.",
            exchangeCode,
            originalCode
        );
    }

    private static async Task<Pair?> FindPairAsync(OrderSeedContext c, int seats, bool upgrade)
    {
        var lead = Math.Max(c.Settings.CancelDeadlineHours, c.Settings.ExchangeDeadlineHours) + 1;
        var rows = await c
            .Db.Showtimes.AsNoTracking()
            .Where(s =>
                s.Kind == ShowtimeKind.Regular
                && s.Status == ShowtimeStatus.Scheduled
                && s.StartTime > c.Now.AddHours(lead)
                && s.StartTime < c.Now.AddDays(10)
            )
            .Select(s => new ShowtimeRow(
                s.ShowtimeId,
                s.MovieId,
                s.StartTime,
                s.EndTime,
                s.Room.ScreenType != null ? s.Room.ScreenType.Name : null
            ))
            .ToListAsync(c.Token);

        var attempts = 0;
        foreach (
            var group in rows.GroupBy(r => r.MovieId).Where(g => g.Count() > 1).OrderByDescending(g => g.Count())
        )
        {
            var ordered = group.OrderBy(r => r.StartTime).ToList();
            foreach (var source in ordered)
            foreach (var target in ordered)
            {
                if (source.ShowtimeId == target.ShowtimeId)
                    continue;
                if ((source.ScreenType == target.ScreenType) == upgrade)
                    continue;
                if (++attempts > MaxPairAttempts)
                    return null;

                var oldAllocation = await c.Pool.AllocateFromAsync(
                    c.Db,
                    [ToSeedShowtime(source)],
                    seats,
                    c.Token
                );
                if (oldAllocation is null)
                    continue;

                var newAllocation = await c.Pool.AllocateFromAsync(
                    c.Db,
                    [ToSeedShowtime(target)],
                    seats,
                    c.Token
                );
                if (newAllocation is null)
                    continue;

                var oldAmount = oldAllocation.Seats.Sum(s => s.Price);
                var newAmount = newAllocation.Seats.Sum(s => OrderPricing.RoundToDong(s.Price));
                if (upgrade ? newAmount > oldAmount : newAmount == oldAmount)
                    return new Pair(oldAllocation, newAllocation);
            }
        }

        return null;
    }

    private static SeedShowtime ToSeedShowtime(ShowtimeRow row) =>
        new(
            row.ShowtimeId,
            row.ScreenType,
            row.StartTime,
            row.EndTime,
            ShowtimeStatus.Scheduled
        );
}
