using Cinema.Application.Services.Tax;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class GiftCardUsageSeedGroup : ISeedGroup
{
    private const long GatewayIdBase = 17_000_000;
    private const int MaxPairAttempts = 40;
    private const int ExchangeSeats = 2;
    private const string ExchangeCreditKey = "exchange-credit";
    private const string ExchangeOriginalCode = "DEMOGEXC01";
    private const string ExchangeOrderCode = "DEMOGEXC02";

    private const string PartlyUsedCard = "quynhanh@gift.cinema.local";
    private const string MainCard = "giabao@gift.cinema.local";
    private const string DepletedCard = "minhchau@gift.cinema.local";
    private const string ExpiringCard = "thanhhang@gift.cinema.local";
    private const string BulkSmallCard = "ducminh@gift.cinema.local";
    private const string BulkMidCard = "ngoclan@gift.cinema.local";
    private const string RefundedCard = "thanhson@gift.cinema.local";

    private static readonly string[] CardKeys =
    [
        PartlyUsedCard,
        MainCard,
        DepletedCard,
        ExpiringCard,
        BulkSmallCard,
        BulkMidCard,
        RefundedCard,
    ];

    private enum Outcome
    {
        Paid,
        Pending,
        Expired,
        Cancelled,
    }

    private sealed record Item(string Combo, int Quantity);

    private sealed record CardPart(string Key, decimal? Amount);

    private sealed record Plan(
        string Code,
        string BuyerEmail,
        Outcome Outcome,
        double AgeHours,
        Item[] Items,
        CardPart[] Cards,
        PaymentMethod Gateway
    );

    private sealed record ShowtimeRow(
        int ShowtimeId,
        int MovieId,
        DateTime StartTime,
        DateTime EndTime,
        string? ScreenType
    );

    private sealed record Pair(SeedSeatAllocation Old, SeedSeatAllocation New);

    private sealed class CardState(
        int id,
        decimal faceValue,
        decimal balance,
        decimal reserved,
        GiftCardStatus status,
        DateTime expiresAt
    )
    {
        public int Id { get; } = id;

        public decimal FaceValue { get; } = faceValue;

        public decimal Balance { get; private set; } = balance;

        public decimal Reserved { get; private set; } = reserved;

        public GiftCardStatus Status { get; private set; } = status;

        public DateTime ExpiresAt { get; } = expiresAt;

        public decimal Available => Balance - Reserved;

        public void Reserve(AppDbContext db, Order order, decimal amount, DateTime at)
        {
            Reserved += amount;
            Append(db, order, GiftCardLedgerType.Reserve, 0m, amount, at);
        }

        public void Release(AppDbContext db, Order order, decimal amount, DateTime at)
        {
            Reserved -= amount;
            Append(db, order, GiftCardLedgerType.Release, 0m, -amount, at);
        }

        public void Redeem(AppDbContext db, Order order, decimal amount, DateTime at)
        {
            Balance -= amount;
            Reserved -= amount;
            Status = Balance <= 0m ? GiftCardStatus.Depleted : GiftCardStatus.InUse;
            Append(db, order, GiftCardLedgerType.Redeem, -amount, -amount, at);
        }

        public void Refund(AppDbContext db, Order order, decimal amount, DateTime at)
        {
            Balance += amount;
            if (Status is GiftCardStatus.Expired or GiftCardStatus.Depleted)
                Status = Balance >= FaceValue ? GiftCardStatus.Sent : GiftCardStatus.InUse;

            Append(db, order, GiftCardLedgerType.Refund, amount, 0m, at);
        }

        private void Append(
            AppDbContext db,
            Order order,
            GiftCardLedgerType type,
            decimal balanceChange,
            decimal reservedChange,
            DateTime at
        ) =>
            db.GiftCardLedgers.Add(
                new GiftCardLedger
                {
                    GiftCardId = Id,
                    EntryType = type,
                    BalanceChange = balanceChange,
                    ReservedChange = reservedChange,
                    BalanceAfter = Balance,
                    ReservedAfter = Reserved,
                    Order = order,
                    OccurredAt = at,
                }
            );
    }

    private static readonly Plan[] Plans =
    [
        new(
            "DEMOGCUS01",
            SeedEmails.Customer2,
            Outcome.Paid,
            144,
            [new(OrderSeedCombos.Premium, 1), new(OrderSeedCombos.Solo, 1)],
            [new(PartlyUsedCard, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS02",
            SeedEmails.Customer3,
            Outcome.Paid,
            120,
            [new(OrderSeedCombos.Family, 2)],
            [new(MainCard, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS03",
            SeedEmails.Customer1,
            Outcome.Paid,
            96,
            [new(OrderSeedCombos.Couple, 1)],
            [new(DepletedCard, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS04",
            SeedEmails.Customer2,
            Outcome.Cancelled,
            96,
            [new(OrderSeedCombos.Family, 1), new(OrderSeedCombos.Premium, 1)],
            [new(RefundedCard, null)],
            PaymentMethod.Momo
        ),
        new(
            "DEMOGCUS05",
            SeedEmails.Customer1,
            Outcome.Paid,
            72,
            [new(OrderSeedCombos.Family, 2)],
            [new(BulkSmallCard, null), new(BulkMidCard, null)],
            PaymentMethod.Stripe
        ),
        new(
            "DEMOGCUS06",
            SeedEmails.Customer3,
            Outcome.Paid,
            48,
            [new(OrderSeedCombos.Caramel, 2)],
            [new(MainCard, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS07",
            SeedEmails.Customer4,
            Outcome.Paid,
            24,
            [new(OrderSeedCombos.Family, 3)],
            [new(ExpiringCard, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS08",
            SeedEmails.Customer2,
            Outcome.Expired,
            3,
            [new(OrderSeedCombos.Solo, 1)],
            [new(PartlyUsedCard, 62_000m)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS09",
            SeedEmails.Customer1,
            Outcome.Paid,
            2,
            [new(OrderSeedCombos.Solo, 1)],
            [new(ExchangeCreditKey, null)],
            PaymentMethod.VNPay
        ),
        new(
            "DEMOGCUS10",
            SeedEmails.Customer2,
            Outcome.Pending,
            0.05,
            [new(OrderSeedCombos.Premium, 2)],
            [new(MainCard, 200_000m)],
            PaymentMethod.VNPay
        ),
    ];

    public string Name => "gift-card-usage";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        if (await c.ExistsAsync(Plans[0].Code))
            return;

        var cards = await LoadCardsAsync(c);
        if (cards.Count == 0)
            return;

        var exchangeCredit = await SeedExchangeCreditAsync(c);
        if (exchangeCredit is not null)
            cards[ExchangeCreditKey] = exchangeCredit;

        var seeded = 0;
        foreach (var plan in Plans.OrderByDescending(p => p.AgeHours))
        {
            if (await SeedPlanAsync(c, plan, Array.IndexOf(Plans, plan) + 1, cards))
                seeded++;
        }

        await ApplyCardsAsync(c, cards.Values);

        c.Logger.LogInformation(
            "Seeded {Orders} gift card payment orders across {Cards} gift cards.",
            seeded,
            cards.Count
        );
    }

    private static async Task<Dictionary<string, CardState>> LoadCardsAsync(OrderSeedContext c)
    {
        var rows = await c
            .Db.GiftCards.AsNoTracking()
            .Where(g =>
                g.RecipientEmail != null
                && CardKeys.Contains(g.RecipientEmail)
                && g.Status == GiftCardStatus.Sent
                && g.Balance == g.FaceValue
                && g.ReservedAmount == 0m
            )
            .Select(g => new
            {
                Key = g.RecipientEmail!,
                g.GiftCardId,
                g.FaceValue,
                g.Balance,
                g.ReservedAmount,
                g.Status,
                g.ExpiresAt,
            })
            .ToListAsync(c.Token);

        return rows.GroupBy(r => r.Key)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var row = g.First();
                    return new CardState(
                        row.GiftCardId,
                        row.FaceValue,
                        row.Balance,
                        row.ReservedAmount,
                        row.Status,
                        row.ExpiresAt
                    );
                }
            );
    }

    private static async Task<bool> SeedPlanAsync(
        OrderSeedContext c,
        Plan plan,
        int sequence,
        Dictionary<string, CardState> cards
    )
    {
        if (await c.ExistsAsync(plan.Code))
            return false;

        if (!c.Buyers.TryGetValue(plan.BuyerEmail, out var buyer))
        {
            c.Logger.LogWarning(
                "Skip seeding order {OrderCode}: customer {Email} not found.",
                plan.Code,
                plan.BuyerEmail
            );
            return false;
        }

        var createdAt = c.Now.AddHours(-plan.AgeHours);
        var order = OrderSeedKit.NewOrder(
            plan.Code,
            OrderType.Combo,
            SalesChannel.Online,
            createdAt,
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        foreach (var item in plan.Items)
        {
            if (!c.Combos.TryGetValue(item.Combo, out var combo))
            {
                c.Logger.LogWarning(
                    "Skip seeding order {OrderCode}: combo {Combo} not found.",
                    plan.Code,
                    item.Combo
                );
                return false;
            }

            OrderSeedKit.AddCombo(order, combo, item.Quantity, null);
        }

        OrderSeedKit.FinalizeAmounts(order);

        var parts = new List<(CardState Card, decimal Amount)>();
        var due = order.FinalAmount;
        foreach (var part in plan.Cards)
        {
            if (!cards.TryGetValue(part.Key, out var card))
            {
                c.Logger.LogWarning(
                    "Skip seeding order {OrderCode}: gift card {Card} not available.",
                    plan.Code,
                    part.Key
                );
                return false;
            }

            var amount = OrderPricing.RoundToDong(
                Math.Min(part.Amount ?? card.Available, Math.Min(card.Available, due))
            );
            if (amount <= 0m)
            {
                c.Logger.LogWarning(
                    "Skip seeding order {OrderCode}: gift card {Card} has no usable balance.",
                    plan.Code,
                    part.Key
                );
                return false;
            }

            parts.Add((card, amount));
            due -= amount;
        }

        var reservedAt = createdAt.AddMinutes(1);
        var paidAt = createdAt.AddMinutes(3);
        foreach (var (card, amount) in parts)
            card.Reserve(c.Db, order, amount, reservedAt);

        switch (plan.Outcome)
        {
            case Outcome.Pending:
                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Reserved, createdAt);
                order.Status = OrderStatus.Pending;
                await c.SaveAsync(order, null, []);
                return true;

            case Outcome.Expired:
                var expiredAt = order.ExpiresAt!.Value;
                foreach (var (card, amount) in parts)
                    card.Release(c.Db, order, amount, expiredAt);

                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Released, expiredAt);
                order.Status = OrderStatus.Expired;
                await c.SaveAsync(order, null, []);
                return true;
        }

        var giftCharges = new List<(CardState Card, PaymentTransaction Charge, GiftCardRevenueEntry Recognized)>();
        var index = sequence * 10;
        foreach (var (card, amount) in parts)
        {
            card.Redeem(c.Db, order, amount, paidAt);

            var charge = new PaymentTransaction
            {
                Type = PaymentTransactionType.Charge,
                Method = PaymentMethod.GiftCard,
                Amount = amount,
                TransactionCode = $"{order.OrderCode}{UnixSeconds(paidAt)}G{index++:X6}",
                Status = PaymentStatus.Success,
                CreatedAt = paidAt,
                CompletedAt = paidAt,
                PerformedByUserId = buyer.UserId,
                GiftCardId = card.Id,
            };
            order.PaymentTransactions.Add(charge);
            giftCharges.Add((card, charge, Recognize(c, order, card, charge, amount, paidAt)));
        }

        PaymentTransaction? gatewayCharge = null;
        if (due > 0m)
            gatewayCharge = AddGatewayCharge(order, plan.Gateway, due, paidAt, sequence);

        if (plan.Outcome == Outcome.Paid)
        {
            OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Committed, paidAt);
            order.Status = OrderStatus.Confirmed;
            await c.SaveAsync(order, paidAt, []);
            return true;
        }

        var cancelledAt = createdAt.AddHours(22);
        var note = OrderSeedContext.CancelOrderNote(order.OrderCode);
        foreach (var (card, charge, recognized) in giftCharges)
        {
            card.Refund(c.Db, order, charge.Amount, cancelledAt);

            var refund = new PaymentTransaction
            {
                Type = PaymentTransactionType.Refund,
                Method = PaymentMethod.GiftCard,
                Amount = charge.Amount,
                TransactionCode = $"{charge.TransactionCode}R0001",
                Status = PaymentStatus.Success,
                CreatedAt = cancelledAt,
                CompletedAt = cancelledAt,
                PerformedByUserId = buyer.UserId,
                OriginalTransaction = charge,
                Note = note,
                GiftCardId = card.Id,
            };
            order.PaymentTransactions.Add(refund);
            Reverse(c, order, card, refund, recognized, cancelledAt);
        }

        if (gatewayCharge is not null)
            OrderSeedKit.AddRefund(
                order,
                gatewayCharge,
                gatewayCharge.Amount,
                cancelledAt,
                buyer.UserId,
                note,
                1
            );

        OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Released, cancelledAt);
        OrderSeedKit.MarkCancelled(
            order,
            CancelReason.CustomerChangedMind,
            CancelledBy.Customer,
            cancelledAt
        );
        await c.SaveAsync(order, paidAt, [order.FinalAmount]);
        return true;
    }

    private static GiftCardRevenueEntry Recognize(
        OrderSeedContext c,
        Order order,
        CardState card,
        PaymentTransaction charge,
        decimal amount,
        DateTime at
    )
    {
        var split = VatCalculator.Split(amount, c.Settings.GiftCardVatPercent);
        var entry = new GiftCardRevenueEntry
        {
            GiftCardId = card.Id,
            Order = order,
            PaymentTransaction = charge,
            EntryType = GiftCardRevenueEntryType.Recognized,
            Amount = split.GrossAmount,
            NetAmount = split.NetAmount,
            TaxAmount = split.TaxAmount,
            TaxRatePercent = split.RatePercent,
            BusinessDate = BusinessDay.Of(at, c.Settings.OpeningTime, c.Settings.ClosingTime),
            OccurredAt = at,
        };
        c.Db.GiftCardRevenueEntries.Add(entry);
        return entry;
    }

    private static void Reverse(
        OrderSeedContext c,
        Order order,
        CardState card,
        PaymentTransaction refund,
        GiftCardRevenueEntry recognized,
        DateTime at
    ) =>
        c.Db.GiftCardRevenueEntries.Add(
            new GiftCardRevenueEntry
            {
                GiftCardId = card.Id,
                Order = order,
                PaymentTransaction = refund,
                RecognizedEntry = recognized,
                EntryType = GiftCardRevenueEntryType.Reversed,
                Amount = -recognized.Amount,
                NetAmount = -recognized.NetAmount,
                TaxAmount = -recognized.TaxAmount,
                TaxRatePercent = recognized.TaxRatePercent,
                BusinessDate = BusinessDay.Of(at, c.Settings.OpeningTime, c.Settings.ClosingTime),
                OccurredAt = at,
            }
        );

    private static PaymentTransaction AddGatewayCharge(
        Order order,
        PaymentMethod method,
        decimal amount,
        DateTime at,
        int sequence
    )
    {
        var charge = new PaymentTransaction
        {
            Type = PaymentTransactionType.Charge,
            Method = method,
            Amount = amount,
            TransactionCode = $"{order.OrderCode}{UnixSeconds(at)}0",
            GatewayTransactionId = (GatewayIdBase + sequence * 10).ToString(),
            GatewayResponseCode = OrderSeedKit.VnPaySuccessCode,
            Status = PaymentStatus.Success,
            CreatedAt = at,
            CompletedAt = at.AddMinutes(1),
        };
        order.PaymentTransactions.Add(charge);
        return charge;
    }

    private static long UnixSeconds(DateTime at) =>
        new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static async Task ApplyCardsAsync(
        OrderSeedContext c,
        IEnumerable<CardState> states
    )
    {
        var byId = states.ToDictionary(s => s.Id);
        var ids = byId.Keys.ToList();
        var rows = await c.Db.GiftCards.Where(g => ids.Contains(g.GiftCardId)).ToListAsync(c.Token);
        foreach (var row in rows)
        {
            var state = byId[row.GiftCardId];
            row.Balance = state.Balance;
            row.ReservedAmount = state.Reserved;
            row.Status = state.Status;
        }

        await c.Db.SaveChangesAsync(c.Token);
        c.Db.ChangeTracker.Clear();
    }

    private static async Task<CardState?> SeedExchangeCreditAsync(OrderSeedContext c)
    {
        if (await c.ExistsAsync(ExchangeOriginalCode) || await c.ExistsAsync(ExchangeOrderCode))
            return null;

        if (!c.Buyers.TryGetValue(SeedEmails.Customer1, out var buyer))
        {
            c.Logger.LogWarning(
                "Skip seeding exchange credit {OrderCode}: customer {Email} not found.",
                ExchangeOrderCode,
                SeedEmails.Customer1
            );
            return null;
        }

        var pair = await FindDowngradePairAsync(c);
        if (pair is null)
        {
            c.Logger.LogWarning(
                "Skip seeding exchange credit {OrderCode}: no suitable cheaper showtime of the same movie.",
                ExchangeOrderCode
            );
            return null;
        }

        var db = c.Db;
        var originalCreatedAt = c.Now.AddHours(-20);
        var original = OrderSeedKit.NewOrder(
            ExchangeOriginalCode,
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
            ExchangeOrderCode,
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

        var newLines = new List<OrderLine>(ExchangeSeats);
        for (var i = 0; i < ExchangeSeats; i++)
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
                    ExchangeOrderCode,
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
        var credit = OrderPricing.RoundToDong(oldAmount - newAmount);
        if (credit <= 0m)
            return null;

        exchange.TotalAmount = newAmount;
        exchange.FinalAmount = 0m;
        exchange.DiscountAmount = newAmount;
        exchange.Status = OrderStatus.Confirmed;

        var exchangedAt = exchangeCreatedAt.AddMinutes(3);
        var card = new GiftCard
        {
            Code = GiftCardCodes.Generate(),
            Type = GiftCardType.ExchangeCredit,
            FaceValue = credit,
            Balance = credit,
            ReservedAmount = 0m,
            PurchaserUserId = buyer.UserId,
            ExpiresAt = exchangedAt.AddDays(c.Settings.ExchangeCreditValidityDays),
            Status = GiftCardStatus.Sent,
            CreatedAt = exchangedAt,
        };
        card.LedgerEntries.Add(
            new GiftCardLedger
            {
                EntryType = GiftCardLedgerType.Issue,
                BalanceChange = credit,
                ReservedChange = 0m,
                BalanceAfter = credit,
                ReservedAfter = 0m,
                Order = exchange,
                OccurredAt = exchangedAt,
            }
        );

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
        db.GiftCards.Add(card);
        for (var i = 0; i < ExchangeSeats; i++)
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
        var state = new CardState(
            card.GiftCardId,
            card.FaceValue,
            card.Balance,
            card.ReservedAmount,
            card.Status,
            card.ExpiresAt
        );
        db.ChangeTracker.Clear();
        c.Logger.LogInformation(
            "Seeded exchange {ExchangeCode} of order {OrderCode} with credit {Credit}.",
            ExchangeOrderCode,
            ExchangeOriginalCode,
            credit
        );
        return state;
    }

    private static async Task<Pair?> FindDowngradePairAsync(OrderSeedContext c)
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
            var group in rows.GroupBy(r => r.MovieId)
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Count())
        )
        {
            var ordered = group.OrderBy(r => r.StartTime).ToList();
            foreach (var source in ordered)
            foreach (var target in ordered)
            {
                if (source.ShowtimeId == target.ShowtimeId || source.ScreenType == target.ScreenType)
                    continue;
                if (++attempts > MaxPairAttempts)
                    return null;

                var oldAllocation = await c.Pool.AllocateFromAsync(
                    c.Db,
                    [ToSeedShowtime(source)],
                    ExchangeSeats,
                    c.Token
                );
                if (oldAllocation is null)
                    continue;

                var newAllocation = await c.Pool.AllocateFromAsync(
                    c.Db,
                    [ToSeedShowtime(target)],
                    ExchangeSeats,
                    c.Token
                );
                if (newAllocation is null)
                    continue;

                var oldAmount = oldAllocation.Seats.Sum(s => s.Price);
                var newAmount = newAllocation.Seats.Sum(s => OrderPricing.RoundToDong(s.Price));
                if (newAmount < oldAmount)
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
