using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal sealed class OrderSeedVolumeRun(
    OrderSeedContext c,
    Random random,
    IReadOnlyList<SeedBuyer> buyers,
    IReadOnlyList<SeedStaff> staff,
    IReadOnlyList<Combo> combos,
    IReadOnlyList<SeedShowtime> showtimes
)
{
    private enum Outcome
    {
        Confirmed,
        PartialRefund,
        Cancelled,
        Expired,
        Pending,
    }

    private readonly int[] _weights =
    [
        .. showtimes.Select(s => OrderSeedVolume.ShowtimeWeight(s.StartTime, c.Now)),
    ];

    private int HoldMinutes => c.Settings.HoldDurationMinutes;

    public async Task<bool> SeedOrderAsync(int sequence)
    {
        c.Db.ChangeTracker.Clear();
        var code = OrderSeedVolume.Code(sequence);
        var channel = OrderSeedVolume.Pick(
            random,
            (SalesChannel.Online, 62),
            (SalesChannel.Counter, 38)
        );
        var comboOnly = random.Next(100) < (channel == SalesChannel.Counter ? 7 : 3);
        return comboOnly
            ? await SeedComboOnlyAsync(code, sequence, channel)
            : await SeedTicketOrderAsync(code, sequence, channel);
    }

    private async Task<bool> SeedTicketOrderAsync(string code, int sequence, SalesChannel channel)
    {
        var seatCount = OrderSeedVolume.Pick(
            random,
            (1, 15),
            (2, 45),
            (3, 15),
            (4, 15),
            (5, 5),
            (6, 5)
        );
        var candidates = Enumerable
            .Range(0, 6)
            .Select(_ => Draw())
            .DistinctBy(s => s.ShowtimeId)
            .ToList();
        var allocation = await c.Pool.AllocateFromAsync(c.Db, candidates, seatCount, c.Token);
        if (allocation is null)
        {
            c.Logger.LogWarning("Skip seeding order {OrderCode}: no free seats.", code);
            return false;
        }

        var showtime = allocation.Showtime;
        var future = showtime.StartTime > c.Now;
        var combo = combos.Count > 0 && random.Next(100) < 55 ? PickCombo() : null;
        var quantity = combo is null
            ? 0
            : OrderSeedVolume.Pick(random, (1, 60), (2, 30), (3, 10));
        var outcome = RollOutcome(channel, future, combo is not null);
        var (buyer, employee) = PickActors(channel);
        var (name, phone) = buyer is null
            ? OrderSeedVolume.WalkInCustomer(random)
            : (buyer.FullName, buyer.Phone);
        var createdAt =
            outcome == Outcome.Pending
                ? c.Now.AddMinutes(-random.Next(1, Math.Max(2, HoldMinutes - 3)))
                : OrderSeedVolume.CreatedAt(
                    random,
                    channel,
                    showtime.StartTime,
                    c.Now,
                    HoldMinutes
                );

        var order = OrderSeedKit.NewOrder(
            code,
            OrderType.Ticket,
            channel,
            createdAt,
            HoldMinutes,
            buyer?.UserId,
            name,
            phone,
            employee?.EmployeeId
        );
        var tickets = OrderSeedKit.AddTickets(order, allocation);
        if (combo is not null)
            OrderSeedKit.AddCombo(order, combo, quantity, showtime.ShowtimeId);

        if (buyer is not null)
            OrderSeedKit.ApplyTierDiscount(
                order,
                await OrderSeedKit.ResolveTierAsync(c.Db, buyer.UserId, c.Now, c.Token)
            );

        OrderSeedKit.FinalizeAmounts(order);

        switch (outcome)
        {
            case Outcome.Pending:
                OrderSeedKit.HoldSeats(order, tickets);
                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Reserved, order.CreatedAt);
                await c.SaveAsync(order, null, [], tickets);
                break;
            case Outcome.Expired:
                if (channel == SalesChannel.Online && random.Next(100) < 60)
                    OrderSeedVolume.AddGatewayCharge(
                        order,
                        OrderSeedVolume.PickGateway(random),
                        order.FinalAmount,
                        order.CreatedAt.AddMinutes(1),
                        sequence,
                        0,
                        null,
                        false
                    );

                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Released, order.ExpiresAt!.Value);
                order.Status = OrderStatus.Expired;
                await c.SaveAsync(order, null, []);
                break;
            default:
                await SeedPaidAsync(
                    order,
                    tickets,
                    showtime,
                    outcome,
                    channel,
                    buyer,
                    employee,
                    sequence
                );
                break;
        }

        return true;
    }

    private async Task SeedPaidAsync(
        Order order,
        IReadOnlyList<SeedTicket> tickets,
        SeedShowtime showtime,
        Outcome outcome,
        SalesChannel channel,
        SeedBuyer? buyer,
        SeedStaff? employee,
        int sequence
    )
    {
        var paidAt = order.CreatedAt.AddMinutes(3);
        var charges = Pay(order, channel, employee, paidAt, sequence);
        OrderSeedKit.IssueTickets(order, tickets, keepSeatsBooked: outcome != Outcome.Cancelled);
        OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Committed, paidAt);

        var refunded = 0m;
        if (outcome == Outcome.Cancelled)
        {
            var (reason, cancelledBy, performedBy) = PickCancellation(channel, buyer, employee);
            var cancelledAt = OrderSeedVolume.CancelledAt(
                random,
                paidAt,
                showtime.StartTime,
                c.Now
            );
            refunded = Refund(
                order,
                charges,
                cancelledBy == CancelledBy.Customer ? c.Settings.CancelRefundPercent : 100m,
                0m,
                cancelledAt,
                performedBy,
                OrderSeedContext.CancelOrderNote(order.OrderCode),
                true
            );
            OrderSeedKit.MarkCancelled(order, reason, cancelledBy, cancelledAt);
        }
        else
        {
            order.Status = OrderStatus.Confirmed;
            if (showtime.StartTime < c.Now && random.Next(100) < 90)
            {
                OrderSeedKit.CheckIn(
                    tickets,
                    showtime.StartTime.AddMinutes(-random.Next(5, 26))
                );
                OrderSeedKit.FulfillCombos(order);
            }

            if (outcome == Outcome.PartialRefund)
                refunded = RefundComboUnits(order, charges, paidAt, channel, employee);
        }

        await SaveWithLoyaltyAsync(order, buyer, paidAt, refunded);
    }

    private async Task<bool> SeedComboOnlyAsync(string code, int sequence, SalesChannel channel)
    {
        if (combos.Count == 0)
            return false;

        var anchor = Enumerable
            .Range(0, 20)
            .Select(_ => Draw())
            .FirstOrDefault(s => s.StartTime < c.Now);
        if (anchor is null)
            return false;

        var latest = c.Now.AddMinutes(-(HoldMinutes + 6));
        var createdAt = anchor.StartTime.AddMinutes(-random.Next(0, 45));
        if (createdAt > latest)
            createdAt = latest;

        var (buyer, employee) = PickActors(channel);
        var (name, phone) = buyer is null
            ? OrderSeedVolume.WalkInCustomer(random)
            : (buyer.FullName, buyer.Phone);
        var order = OrderSeedKit.NewOrder(
            code,
            OrderType.Combo,
            channel,
            createdAt,
            HoldMinutes,
            buyer?.UserId,
            name,
            phone,
            employee?.EmployeeId
        );
        var lineCount = OrderSeedVolume.Pick(random, (1, 60), (2, 40));
        for (var i = 0; i < lineCount; i++)
            OrderSeedKit.AddCombo(
                order,
                PickCombo(),
                OrderSeedVolume.Pick(random, (1, 55), (2, 35), (3, 10)),
                null
            );

        OrderSeedKit.FinalizeAmounts(order);

        var paidAt = createdAt.AddMinutes(3);
        Pay(order, channel, employee, paidAt, sequence);
        OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Committed, paidAt);
        if (channel == SalesChannel.Counter || createdAt < c.Now.AddDays(-1))
            OrderSeedKit.FulfillCombos(order);

        order.Status = OrderStatus.Confirmed;
        await c.SaveAsync(order, paidAt, []);
        return true;
    }

    private async Task SaveWithLoyaltyAsync(
        Order order,
        SeedBuyer? buyer,
        DateTime paidAt,
        decimal refunded
    )
    {
        if (buyer is not null && refunded > 0m)
        {
            var paid = order
                .Lines.Where(l => l.LineType is OrderLineType.Ticket or OrderLineType.Combo)
                .Sum(l => l.PaidAmount);
            order.LoyaltyReversedAmount = OrderRefundCalculator.LoyaltyReversalBase(
                paid,
                order.FinalAmount,
                refunded
            );
        }

        await c.SaveAsync(order, paidAt, refunded > 0m ? [refunded] : []);
    }

    private List<PaymentTransaction> Pay(
        Order order,
        SalesChannel channel,
        SeedStaff? employee,
        DateTime paidAt,
        int sequence
    )
    {
        var charges = new List<PaymentTransaction>();
        var amount = order.FinalAmount;
        var index = 0;

        if (channel == SalesChannel.Online)
        {
            var method = OrderSeedVolume.PickGateway(random);
            if (random.Next(100) < 7)
                OrderSeedVolume.AddGatewayCharge(
                    order,
                    method,
                    amount,
                    paidAt.AddMinutes(-2),
                    sequence,
                    index++,
                    null,
                    false
                );

            if (random.Next(100) < 6)
            {
                var first = Math.Floor(amount * 0.6m / 1_000m) * 1_000m;
                charges.Add(
                    OrderSeedVolume.AddGatewayCharge(
                        order,
                        method,
                        first,
                        paidAt,
                        sequence,
                        index++,
                        null,
                        true
                    )
                );
                charges.Add(
                    OrderSeedVolume.AddGatewayCharge(
                        order,
                        OrderSeedVolume.OtherGateway(method),
                        amount - first,
                        paidAt.AddMinutes(1),
                        sequence,
                        index,
                        null,
                        true
                    )
                );
                return charges;
            }

            charges.Add(
                OrderSeedVolume.AddGatewayCharge(
                    order,
                    method,
                    amount,
                    paidAt,
                    sequence,
                    index,
                    null,
                    true
                )
            );
            return charges;
        }

        var staffUserId = employee!.UserId;
        if (random.Next(100) < 8)
        {
            var cashPart = Math.Floor(amount * 0.4m / 10_000m) * 10_000m;
            if (cashPart > 0m && cashPart < amount)
            {
                charges.Add(AddCash(order, cashPart, paidAt, staffUserId, index++));
                charges.Add(
                    OrderSeedVolume.AddGatewayCharge(
                        order,
                        OrderSeedVolume.Pick(
                            random,
                            (PaymentMethod.VNPay, 1),
                            (PaymentMethod.Momo, 1)
                        ),
                        amount - cashPart,
                        paidAt.AddMinutes(1),
                        sequence,
                        index,
                        staffUserId,
                        true
                    )
                );
                return charges;
            }
        }

        var counterMethod = OrderSeedVolume.Pick(
            random,
            (PaymentMethod.Cash, 70),
            (PaymentMethod.VNPay, 15),
            (PaymentMethod.Momo, 15)
        );
        charges.Add(
            counterMethod == PaymentMethod.Cash
                ? AddCash(order, amount, paidAt, staffUserId, index)
                : OrderSeedVolume.AddGatewayCharge(
                    order,
                    counterMethod,
                    amount,
                    paidAt,
                    sequence,
                    index,
                    staffUserId,
                    true
                )
        );
        return charges;
    }

    private PaymentTransaction AddCash(
        Order order,
        decimal amount,
        DateTime at,
        int staffUserId,
        int index
    ) =>
        OrderSeedKit.AddCashCharge(
            order,
            amount,
            OrderSeedKit.RoundUpTo(
                amount,
                OrderSeedVolume.Pick(random, (10_000m, 50), (50_000m, 50))
            ),
            at,
            staffUserId,
            index
        );

    private decimal RefundComboUnits(
        Order order,
        IReadOnlyList<PaymentTransaction> charges,
        DateTime paidAt,
        SalesChannel channel,
        SeedStaff? employee
    )
    {
        var comboLine = order.Lines.First(l => l.LineType == OrderLineType.Combo);
        var steps = comboLine.Quantity >= 2 && random.Next(100) < 35 ? 2 : 1;
        var latest = c.Now.AddMinutes(-1);
        var baseAt = paidAt.AddMinutes(random.Next(20, 600));
        if (baseAt > latest)
            baseAt = latest;

        var performedBy = channel == SalesChannel.Online ? c.AdminUserId : employee!.UserId;
        var refunded = 0m;
        for (var step = 0; step < steps; step++)
        {
            var amount = OrderRefundCalculator.LineRefundAmount(
                comboLine.PaidAmount,
                comboLine.Quantity,
                comboLine.RefundedQuantity,
                1,
                100m
            );
            var at = baseAt.AddMinutes(step * 10);
            var gained = Refund(
                order,
                charges,
                null,
                amount,
                at > latest ? latest : at,
                performedBy,
                null,
                false
            );
            if (gained <= 0m)
                break;

            comboLine.RefundedAmount += gained;
            comboLine.RefundedQuantity += 1;
            refunded += gained;
        }

        return refunded;
    }

    private decimal Refund(
        Order order,
        IReadOnlyList<PaymentTransaction> charges,
        decimal? percent,
        decimal amount,
        DateTime at,
        int? performedBy,
        string? note,
        bool allowIssues
    )
    {
        var capacities = charges
            .Select(charge =>
                OrderRefundCalculator.NetRefundable(
                    charge.Amount - RefundedOn(order, charge),
                    charge.GatewayFee
                )
            )
            .ToList();
        var capacity = capacities.Sum();
        var total = Math.Min(
            capacity,
            percent is { } p ? OrderPricing.RoundToDong(capacity * p / 100m) : amount
        );
        if (total <= 0m)
            return 0m;

        var amounts = OrderRefundCalculator.AllocateAmounts(total, capacities);
        var index = order.PaymentTransactions.Count(t => t.Type == PaymentTransactionType.Refund);
        var counted = 0m;
        for (var i = 0; i < charges.Count; i++)
        {
            if (amounts[i] <= 0m)
                continue;

            index++;
            if (AddOneRefund(order, charges[i], amounts[i], at, performedBy, note, index, allowIssues))
                counted += amounts[i];
        }

        return counted;
    }

    private bool AddOneRefund(
        Order order,
        PaymentTransaction charge,
        decimal amount,
        DateTime at,
        int? performedBy,
        string? note,
        int index,
        bool allowIssues
    )
    {
        var recent = allowIssues && at > c.Now.AddDays(-3);
        if (charge.Method == PaymentMethod.Cash)
        {
            if (recent && random.Next(100) < 15)
            {
                OrderSeedKit.AddPendingCashRefund(order, charge, amount, at, note, index);
                return true;
            }

            OrderSeedKit.AddRefund(order, charge, amount, at, performedBy, note, index);
            return true;
        }

        var refund = OrderSeedKit.AddRefund(order, charge, amount, at, performedBy, note, index);
        var roll = allowIssues ? random.Next(100) : 100;
        if (roll < 8)
        {
            refund.Status = PaymentStatus.Failed;
            refund.CompletedAt = null;
            refund.GatewayTransactionId = null;
            refund.RefundAttemptCount = 3;
            refund.LastRefundAttemptAt = at;
            charge.NeedsManualRefund = true;
            return false;
        }

        if (recent && roll < 23)
        {
            refund.Status = PaymentStatus.Pending;
            refund.CompletedAt = null;
            refund.GatewayTransactionId = null;
            refund.RefundAttemptCount = 1;
            refund.LastRefundAttemptAt = at;
        }

        return true;
    }

    private static decimal RefundedOn(Order order, PaymentTransaction charge) =>
        order
            .PaymentTransactions.Where(t =>
                t.Type == PaymentTransactionType.Refund
                && t.Status != PaymentStatus.Failed
                && ReferenceEquals(t.OriginalTransaction, charge)
            )
            .Sum(t => t.Amount);

    private (CancelReason Reason, CancelledBy CancelledBy, int? PerformedBy) PickCancellation(
        SalesChannel channel,
        SeedBuyer? buyer,
        SeedStaff? employee
    )
    {
        if (channel == SalesChannel.Counter)
            return (
                OrderSeedVolume.Pick(
                    random,
                    (CancelReason.CustomerChangedMind, 60),
                    (CancelReason.Other, 40)
                ),
                CancelledBy.Staff,
                employee!.UserId
            );

        if (random.Next(100) < 80)
            return (
                OrderSeedVolume.Pick(
                    random,
                    (CancelReason.CustomerChangedMind, 70),
                    (CancelReason.DuplicateOrder, 15),
                    (CancelReason.Other, 15)
                ),
                CancelledBy.Customer,
                buyer!.UserId
            );

        return (CancelReason.Other, CancelledBy.Admin, c.AdminUserId);
    }

    private Outcome RollOutcome(SalesChannel channel, bool future, bool hasCombo)
    {
        var partial = hasCombo ? 1 : 0;
        return (channel, future) switch
        {
            (SalesChannel.Online, true) => OrderSeedVolume.Pick(
                random,
                (Outcome.Confirmed, 56),
                (Outcome.PartialRefund, 6 * partial),
                (Outcome.Cancelled, 16),
                (Outcome.Expired, 10),
                (Outcome.Pending, 12)
            ),
            (SalesChannel.Online, false) => OrderSeedVolume.Pick(
                random,
                (Outcome.Confirmed, 78),
                (Outcome.Cancelled, 12),
                (Outcome.Expired, 10)
            ),
            (_, true) => OrderSeedVolume.Pick(
                random,
                (Outcome.Confirmed, 82),
                (Outcome.PartialRefund, 4 * partial),
                (Outcome.Cancelled, 12),
                (Outcome.Expired, 2)
            ),
            _ => OrderSeedVolume.Pick(
                random,
                (Outcome.Confirmed, 90),
                (Outcome.Cancelled, 8),
                (Outcome.Expired, 2)
            ),
        };
    }

    private (SeedBuyer? Buyer, SeedStaff? Employee) PickActors(SalesChannel channel) =>
        channel == SalesChannel.Online
            ? (buyers[random.Next(buyers.Count)], null)
            : (null, staff[random.Next(staff.Count)]);

    private Combo PickCombo() => combos[random.Next(combos.Count)];

    private SeedShowtime Draw()
    {
        var roll = random.Next(_weights.Sum());
        for (var i = 0; i < showtimes.Count; i++)
        {
            if (roll < _weights[i])
                return showtimes[i];

            roll -= _weights[i];
        }

        return showtimes[^1];
    }
}
