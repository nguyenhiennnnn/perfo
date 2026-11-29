using Cinema.Application.Services.Memberships;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class MembershipSeedGroup : ISeedGroup
{
    private const string PlusMonthly = "Perfo Plus - Tháng";
    private const string PlusQuarterly = "Perfo Plus - Quý";
    private const string MaxMonthly = "Perfo Max - Tháng";
    private const string MaxQuarterly = "Perfo Max - Quý";
    private const string LiteMonthly = "Perfo Lite - Tháng (ngừng bán)";

    private enum FreeOrderState
    {
        Pending,
        Upcoming,
        PastCheckedIn,
    }

    private sealed record RefundSpec(DateTime At, MembershipRefundReason Reason);

    private sealed record SubscriptionSpec(
        string Code,
        string BuyerEmail,
        string PlanName,
        DateTime ConfirmedAt,
        DateTime? ValidFrom,
        MembershipSubscriptionStatus Status,
        RefundSpec? Refund
    );

    private sealed record FreeOrderSpec(
        string Code,
        FreeOrderState State,
        int Seats,
        Func<SeedShowtime, DateTime> CreatedAt
    );

    private sealed record SeededSubscription(
        MembershipSubscription Subscription,
        MembershipPlan Plan,
        SeedBuyer Buyer,
        List<MembershipFreeTicket> Tickets
    );

    private sealed record Run(
        OrderSeedContext Context,
        IReadOnlyDictionary<string, MembershipPlan> Plans,
        HashSet<int> NonRegularShowtimeIds
    );

    public string Name => "memberships";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        var plans = await c
            .Db.MembershipPlans.IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(p => p.Name, cancellationToken);
        if (plans.Count == 0)
        {
            c.Logger.LogWarning("Skip seeding memberships: no membership plans found.");
            return;
        }

        var nonRegular = (
            await c
                .Db.Showtimes.AsNoTracking()
                .Where(s => s.Kind != ShowtimeKind.Regular)
                .Select(s => s.ShowtimeId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var shared = new Run(c, plans, nonRegular);
        var now = c.Now;

        var plusEnd = await SeedSubscriptionAsync(
            shared,
            new SubscriptionSpec(
                OrderSeedCodes.MemberActivePlus,
                SeedEmails.Customer1,
                PlusMonthly,
                now.AddDays(-10),
                null,
                MembershipSubscriptionStatus.Active,
                null
            ),
            seeded =>
                AddFreeOrderAsync(
                    shared,
                    seeded,
                    seeded.Tickets[0],
                    new FreeOrderSpec(
                        OrderSeedCodes.FreeTicketPending,
                        FreeOrderState.Pending,
                        2,
                        _ => now.AddMinutes(-4)
                    )
                )
        );
        if (plusEnd is { } queuedStart)
            await SeedSubscriptionAsync(
                shared,
                new SubscriptionSpec(
                    OrderSeedCodes.MemberQueuedRefunded,
                    SeedEmails.Customer1,
                    MaxMonthly,
                    now.AddDays(-3),
                    queuedStart,
                    MembershipSubscriptionStatus.Refunded,
                    new RefundSpec(now.AddDays(-1), MembershipRefundReason.CustomerRequest)
                ),
                null
            );

        var maxEnd = await SeedSubscriptionAsync(
            shared,
            new SubscriptionSpec(
                OrderSeedCodes.MemberActiveMax,
                SeedEmails.Customer2,
                MaxQuarterly,
                now.AddDays(-40),
                null,
                MembershipSubscriptionStatus.Active,
                null
            ),
            seeded =>
                AddFreeOrderAsync(
                    shared,
                    seeded,
                    seeded.Tickets.First(t => t.PeriodIndex == 1 && t.Sequence == 1),
                    new FreeOrderSpec(
                        OrderSeedCodes.FreeTicketUpcoming,
                        FreeOrderState.Upcoming,
                        1,
                        _ => now.AddDays(-2)
                    )
                )
        );
        if (maxEnd is { } plusQueuedStart)
            await SeedSubscriptionAsync(
                shared,
                new SubscriptionSpec(
                    OrderSeedCodes.MemberQueuedPlus,
                    SeedEmails.Customer2,
                    PlusMonthly,
                    now.AddDays(-2),
                    plusQueuedStart,
                    MembershipSubscriptionStatus.Active,
                    null
                ),
                null
            );

        await SeedSubscriptionAsync(
            shared,
            new SubscriptionSpec(
                OrderSeedCodes.MemberExpiredPlus,
                SeedEmails.Customer3,
                PlusMonthly,
                now.AddDays(-50),
                null,
                MembershipSubscriptionStatus.Expired,
                null
            ),
            null
        );

        await SeedSubscriptionAsync(
            shared,
            new SubscriptionSpec(
                OrderSeedCodes.MemberExpiredLite,
                SeedEmails.Customer4,
                LiteMonthly,
                now.AddDays(-70),
                null,
                MembershipSubscriptionStatus.Expired,
                null
            ),
            null
        );

        await SeedSubscriptionAsync(
            shared,
            new SubscriptionSpec(
                OrderSeedCodes.MemberRefundedQuarter,
                SeedEmails.Customer4,
                PlusQuarterly,
                now.AddDays(-35),
                null,
                MembershipSubscriptionStatus.Refunded,
                new RefundSpec(now.AddDays(-2), MembershipRefundReason.AdminException)
            ),
            seeded =>
            {
                var ticket = seeded.Tickets.First(t => t.PeriodIndex == 0 && t.Sequence == 1);
                return AddFreeOrderAsync(
                    shared,
                    seeded,
                    ticket,
                    new FreeOrderSpec(
                        OrderSeedCodes.FreeTicketPastCheckedIn,
                        FreeOrderState.PastCheckedIn,
                        1,
                        showtime =>
                            Clamp(
                                showtime.StartTime.AddHours(-26),
                                ticket.PeriodStart.AddDays(1),
                                ticket.PeriodEnd.AddHours(-1)
                            )
                    )
                );
            }
        );
    }

    private static async Task<DateTime?> SeedSubscriptionAsync(
        Run shared,
        SubscriptionSpec spec,
        Func<SeededSubscription, Task>? attach
    )
    {
        var c = shared.Context;
        var db = c.Db;

        if (await c.ExistsAsync(spec.Code))
            return await db
                .MembershipSubscriptions.AsNoTracking()
                .Where(s => s.Order.OrderCode == spec.Code)
                .Select(s => (DateTime?)s.ValidTo)
                .FirstOrDefaultAsync(c.Token);

        if (
            !c.Buyers.TryGetValue(spec.BuyerEmail, out var buyer)
            || !shared.Plans.TryGetValue(spec.PlanName, out var plan)
        )
        {
            c.Logger.LogWarning(
                "Skip seeding membership order {OrderCode}: customer or plan not found.",
                spec.Code
            );
            return null;
        }

        var order = BuildPurchase(c, spec.Code, buyer, plan, spec.ConfirmedAt);
        var charge = order.PaymentTransactions.First();
        var validFrom = spec.ValidFrom ?? spec.ConfirmedAt;
        var validTo = MembershipPlanRules.AddPeriod(validFrom, plan.Period);
        var asOf = spec.Refund?.At ?? c.Now;
        var months = MembershipRevenueSchedule.Months(validFrom, validTo);
        var amounts = MembershipRevenueSchedule.Split(plan.Price, months);

        var subscription = new MembershipSubscription
        {
            UserId = buyer.UserId,
            MembershipPlanId = plan.MembershipPlanId,
            Order = order,
            ValidFrom = validFrom,
            ValidTo = validTo,
            Status = spec.Refund is null ? spec.Status : MembershipSubscriptionStatus.Refunded,
            CreatedAt = spec.ConfirmedAt,
        };
        if (spec.Status == MembershipSubscriptionStatus.Expired)
            subscription.ExpiryReminderSentAt = validTo.AddDays(
                -c.Settings.MembershipExpiryReminderDays
            );

        var tickets = new List<MembershipFreeTicket>();
        var recognized = 0;
        for (var index = 0; index < months; index++)
        {
            var (start, end) = MembershipRevenueSchedule.Period(validFrom, validTo, months, index);
            if (start > asOf)
                break;

            var occurredAt = Earlier(asOf, start.AddMinutes(30));
            db.MembershipRevenueEntries.Add(
                new MembershipRevenueEntry
                {
                    MembershipSubscription = subscription,
                    MonthIndex = index,
                    PeriodStart = start,
                    PeriodEnd = end,
                    BusinessDate = BusinessDay.Of(
                        occurredAt,
                        c.Settings.OpeningTime,
                        c.Settings.ClosingTime
                    ),
                    Amount = amounts[index],
                    OccurredAt = occurredAt,
                }
            );
            recognized++;

            var grantedAt = Earlier(asOf, start.AddMinutes(index == 0 ? 5 : 10));
            for (var sequence = 1; sequence <= plan.FreeTicketsPerMonth; sequence++)
                tickets.Add(
                    new MembershipFreeTicket
                    {
                        MembershipSubscription = subscription,
                        UserId = buyer.UserId,
                        PeriodIndex = index,
                        Sequence = sequence,
                        PeriodStart = start,
                        PeriodEnd = end,
                        GrantedAt = grantedAt,
                    }
                );
        }

        if (spec.Refund is { } refund)
        {
            var stopped = amounts.Skip(recognized).Sum();
            var byCustomer = refund.Reason == MembershipRefundReason.CustomerRequest;
            subscription.RefundedAt = refund.At;
            subscription.RefundReason = refund.Reason;
            subscription.StoppedRevenueAmount = stopped;

            OrderSeedKit.AddRefund(
                order,
                charge,
                stopped,
                refund.At,
                byCustomer ? buyer.UserId : c.AdminUserId,
                string.Format(Messages.Refund_MembershipDescription, order.OrderCode),
                1
            );
            if (recognized == 0)
                OrderSeedKit.MarkCancelled(
                    order,
                    refund.Reason switch
                    {
                        MembershipRefundReason.CustomerRequest => CancelReason.CustomerChangedMind,
                        MembershipRefundReason.SystemError => CancelReason.PaymentError,
                        _ => CancelReason.Other,
                    },
                    byCustomer ? CancelledBy.Customer : CancelledBy.Admin,
                    refund.At
                );
            else
                order.Lines.First().RefundedAmount += stopped;
        }

        db.Orders.Add(order);
        db.MembershipSubscriptions.Add(subscription);
        db.MembershipFreeTickets.AddRange(tickets);

        await using var transaction = await db.Database.BeginTransactionAsync(c.Token);
        await db.SaveChangesAsync(c.Token);

        if (attach is not null)
            await attach(new SeededSubscription(subscription, plan, buyer, tickets));

        if (spec.Refund is { } revokedAt)
            foreach (var ticket in tickets.Where(t => t.Order is null && t.UsedAt is null))
                ticket.RevokedAt = revokedAt.At;

        await db.SaveChangesAsync(c.Token);
        await transaction.CommitAsync(c.Token);
        db.ChangeTracker.Clear();

        c.Logger.LogInformation(
            "Seeded membership {OrderCode} ({Plan}, {Status}).",
            spec.Code,
            plan.Name,
            subscription.Status
        );
        return validTo;
    }

    private static Order BuildPurchase(
        OrderSeedContext c,
        string code,
        SeedBuyer buyer,
        MembershipPlan plan,
        DateTime confirmedAt
    )
    {
        var purchasedAt = confirmedAt.AddMinutes(-3);
        var order = OrderSeedKit.NewOrder(
            code,
            OrderType.Membership,
            SalesChannel.Online,
            purchasedAt,
            c.Settings.HoldDurationMinutes,
            buyer.UserId,
            buyer.FullName,
            buyer.Phone,
            null
        );
        order.Lines.Add(
            new OrderLine
            {
                LineType = OrderLineType.Fee,
                Description = string.Format(Messages.Order_MembershipLineDescription, plan.Name),
                Quantity = 1,
                UnitListPrice = plan.Price,
                LockedUnitPrice = plan.Price,
                MembershipPlanId = plan.MembershipPlanId,
            }
        );
        OrderSeedKit.FinalizeAmounts(order);
        OrderSeedKit.AddGatewayCharge(
            order,
            PaymentMethod.VNPay,
            order.FinalAmount,
            confirmedAt.AddMinutes(-1)
        );
        order.Status = OrderStatus.Confirmed;
        return order;
    }

    private static async Task AddFreeOrderAsync(
        Run shared,
        SeededSubscription seeded,
        MembershipFreeTicket ticket,
        FreeOrderSpec spec
    )
    {
        var c = shared.Context;
        var db = c.Db;
        if (await c.ExistsAsync(spec.Code))
            return;

        var candidates = spec.State == FreeOrderState.PastCheckedIn
            ? c.Pool.Rows.Where(s =>
                    s.Status != ShowtimeStatus.Cancelled
                    && s.EndTime < c.Now.AddMinutes(-5)
                    && !shared.NonRegularShowtimeIds.Contains(s.ShowtimeId)
                )
                .OrderByDescending(s => s.StartTime)
            : c.Pool.Rows.Where(s =>
                    s.Status == ShowtimeStatus.Scheduled
                    && s.StartTime > c.Now.AddHours(c.Settings.CancelDeadlineHours + 1)
                    && !shared.NonRegularShowtimeIds.Contains(s.ShowtimeId)
                )
                .OrderBy(s => s.StartTime);
        var allocation = await c.Pool.AllocateFromAsync(db, candidates, spec.Seats, c.Token);
        if (allocation is null)
        {
            c.Logger.LogWarning(
                "Skip seeding order {OrderCode}: no suitable showtime with free seats.",
                spec.Code
            );
            return;
        }

        var createdAt = spec.CreatedAt(allocation.Showtime);
        var order = OrderSeedKit.NewOrder(
            spec.Code,
            OrderType.Ticket,
            SalesChannel.Online,
            createdAt,
            c.Settings.HoldDurationMinutes,
            seeded.Buyer.UserId,
            seeded.Buyer.FullName,
            seeded.Buyer.Phone,
            null
        );
        var tickets = OrderSeedKit.AddTickets(order, allocation);
        var covered = tickets[0].Line;
        var value = covered.LockedUnitPrice * covered.Quantity;
        order.PriceAdjustments.Add(
            OrderPricing.BuildAdjustment(
                PriceAdjustmentType.FreeTicket,
                nameof(MembershipFreeTicket),
                ticket.MembershipFreeTicketId,
                [covered],
                [value]
            )
        );
        OrderSeedKit.FinalizeAmounts(order);

        var usedAt = createdAt.AddMinutes(1);
        ticket.Order = order;
        ticket.OrderLine = covered;
        ticket.ShowtimeId = allocation.Showtime.ShowtimeId;
        ticket.ConvertedAmount = value;

        if (spec.State == FreeOrderState.Pending)
        {
            OrderSeedKit.HoldSeats(order, tickets);
            order.Status = OrderStatus.Pending;
        }
        else
        {
            if (order.FinalAmount > 0m)
                OrderSeedKit.AddGatewayCharge(
                    order,
                    PaymentMethod.VNPay,
                    order.FinalAmount,
                    createdAt
                );
            OrderSeedKit.IssueTickets(order, tickets, keepSeatsBooked: true);
            if (spec.State == FreeOrderState.PastCheckedIn)
                OrderSeedKit.CheckIn(tickets, allocation.Showtime.StartTime.AddMinutes(-10));
            order.Status = OrderStatus.Confirmed;
            ticket.UsedAt = usedAt;
        }

        db.Orders.Add(order);
        await db.SaveChangesAsync(c.Token);

        if (spec.State == FreeOrderState.Pending)
            foreach (var held in tickets)
                held.Seat.HeldByOrderId = order.OrderId;
        else if (seeded.Plan.FreeTicketConversionValue > 0m)
            db.MembershipRevenueConversions.Add(
                new MembershipRevenueConversion
                {
                    MembershipFreeTicket = ticket,
                    MembershipSubscriptionId = seeded.Subscription.MembershipSubscriptionId,
                    MembershipPlanId = seeded.Plan.MembershipPlanId,
                    ShowtimeId = allocation.Showtime.ShowtimeId,
                    BusinessDate = BusinessDay.Of(
                        usedAt,
                        c.Settings.OpeningTime,
                        c.Settings.ClosingTime
                    ),
                    Amount = seeded.Plan.FreeTicketConversionValue,
                    OccurredAt = usedAt,
                }
            );

        c.Logger.LogInformation("Seeded free ticket order {OrderCode}.", spec.Code);
    }

    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;

    private static DateTime Clamp(DateTime value, DateTime min, DateTime max) =>
        value < min ? min : value > max ? max : value;
}
