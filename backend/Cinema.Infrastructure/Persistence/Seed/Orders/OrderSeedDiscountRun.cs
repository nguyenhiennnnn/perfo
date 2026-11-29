using Cinema.Application.Caching;
using Cinema.Application.Services.Bundles;
using Cinema.Application.Services.Pricing;
using Cinema.Application.Services.Promotions;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal sealed class OrderSeedDiscountRun(
    OrderSeedContext c,
    Random random,
    IReadOnlyList<SeedBuyer> buyers,
    IReadOnlyList<SeedStaff> staff,
    IReadOnlyList<Combo> combos,
    IReadOnlyList<DiscountShowtime> showtimes,
    IReadOnlyList<PromotionSnapshot> promotions,
    IReadOnlyList<BundleSnapshot> bundles,
    IReadOnlyDictionary<int, TicketTypeSnapshot> ticketTypes,
    Dictionary<int, DateTime> firstPurchaseAt
)
{
    private readonly int[] _weights =
    [
        .. showtimes.Select(s => OrderSeedVolume.ShowtimeWeight(s.Seed.StartTime, c.Now)),
    ];

    private readonly Dictionary<int, Combo> _comboById = combos.ToDictionary(x => x.ComboId);
    private readonly Dictionary<int, (int Count, decimal Amount)> _promotionTotals = [];
    private readonly Dictionary<(int PromotionId, int UserId), int> _promotionCustomers = [];
    private readonly Dictionary<(int BundleId, DateOnly Date), int> _bundleDaily = [];
    private readonly Dictionary<(int BundleId, int ShowtimeId, int UserId), DateTime> _views = [];
    private int _bundleOrders;

    private int HoldMinutes => c.Settings.HoldDurationMinutes;

    private TicketTypeSnapshot? AdultType =>
        ticketTypes.Values.FirstOrDefault(t =>
            t.PriceMultiplier == 1m
            && !t.RequiresCardVerification
            && t.AllowedAgeRatingIds.Count == 0
            && t.AllowedFromTime is null
            && t.AllowedDaysOfWeek.Count == 0
        );

    public List<DiscountPlan> BuildPlans(int count)
    {
        var plans = new List<DiscountPlan>(count);
        for (var i = 0; i < count; i++)
            plans.Add(NewPlan());

        return [.. plans.OrderBy(p => p.CreatedAt)];
    }

    public async Task<bool> SeedAsync(DiscountPlan plan, int sequence)
    {
        c.Db.ChangeTracker.Clear();
        var code = OrderSeedDiscount.Code(sequence);
        var showtime = plan.Showtime;

        if (
            plan.Bundle is { DailyLimit: { } limit } limited
            && _bundleDaily.GetValueOrDefault((limited.BundleId, showtime.BusinessDate))
                + plan.BundleUnits
                > limit
        )
            return false;

        var allocation = await c.Pool.AllocateFromAsync(
            c.Db,
            [showtime.Seed],
            plan.SeatCount,
            c.Token
        );
        if (allocation is null)
        {
            c.Logger.LogWarning("Skip seeding order {OrderCode}: no free seats.", code);
            return false;
        }

        var (name, phone) = plan.Buyer is null
            ? OrderSeedVolume.WalkInCustomer(random)
            : (plan.Buyer.FullName, plan.Buyer.Phone);
        var order = OrderSeedKit.NewOrder(
            code,
            OrderType.Ticket,
            plan.Channel,
            plan.CreatedAt,
            HoldMinutes,
            plan.Buyer?.UserId,
            name,
            phone,
            plan.Employee?.EmployeeId
        );
        var tickets = OrderSeedKit.AddTickets(order, allocation);
        OrderLine? comboLine = null;
        if (plan.Combo is not null)
            comboLine = OrderSeedKit.AddCombo(
                order,
                plan.Combo,
                plan.ComboQuantity,
                showtime.Seed.ShowtimeId
            );

        if (plan.Bundle is not null && !ComposeBundle(order, tickets, plan))
            return false;

        var tier = plan.Buyer is null
            ? null
            : await OrderSeedKit.ResolveTierAsync(c.Db, plan.Buyer.UserId, c.Now, c.Token);
        ApplyAdjustments(order, plan, tier);
        if (order.PriceAdjustments.Count == 0)
            return false;

        OrderSeedKit.FinalizeAmounts(order);
        if (order.FinalAmount <= 0m)
            return false;

        if (plan.Outcome != DiscountOutcome.Expired)
            RegisterUsage(order, plan);

        if (plan.Bundle is not null)
            _bundleOrders++;

        if (plan.Buyer is { } viewer && plan.Bundle is { } viewed)
            RecordView(viewed, showtime.Seed.ShowtimeId, viewer.UserId, plan.CreatedAt);

        switch (plan.Outcome)
        {
            case DiscountOutcome.Pending:
                OrderSeedKit.HoldSeats(order, tickets);
                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Reserved, order.CreatedAt);
                AddDiscountHolds(order, plan, ResourceHoldStatus.Reserved, order.CreatedAt);
                await c.SaveAsync(order, null, [], tickets);
                break;
            case DiscountOutcome.Expired:
                if (plan.Channel == SalesChannel.Online && random.Next(100) < 60)
                    OrderSeedVolume.AddGatewayCharge(
                        order,
                        OrderSeedVolume.PickGateway(random),
                        order.FinalAmount,
                        order.CreatedAt.AddMinutes(1),
                        sequence + OrderSeedDiscount.GatewaySequenceOffset,
                        0,
                        null,
                        false
                    );

                OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Released, order.ExpiresAt!.Value);
                AddDiscountHolds(order, plan, ResourceHoldStatus.Released, order.ExpiresAt!.Value);
                order.Status = OrderStatus.Expired;
                await c.SaveAsync(order, null, []);
                break;
            default:
                await SeedPaidAsync(order, tickets, comboLine, plan, sequence);
                break;
        }

        return true;
    }

    public List<BundleView> BuildViews()
    {
        var extra = bundles.Count == 0 || buyers.Count == 0 ? 0 : Math.Max(20, _bundleOrders * 3);
        for (var i = 0; i < extra; i++)
        {
            var showtime = Draw();
            var viewedAt = showtime.Seed.StartTime.AddMinutes(-random.Next(30, 2_400));
            var latest = c.Now.AddMinutes(-1);
            if (viewedAt > latest)
                viewedAt = latest;

            var fitting = bundles.Where(b => BundleFits(b, showtime, viewedAt)).ToList();
            if (fitting.Count == 0)
                continue;

            var bundle = fitting[random.Next(fitting.Count)];
            var buyer = buyers[random.Next(buyers.Count)];
            RecordView(bundle, showtime.Seed.ShowtimeId, buyer.UserId, viewedAt);
        }

        return
        [
            .. _views.Select(v => new BundleView
            {
                BundleId = v.Key.BundleId,
                ShowtimeId = v.Key.ShowtimeId,
                UserId = v.Key.UserId,
                ViewedAt = v.Value,
            }),
        ];
    }

    private DiscountPlan NewPlan()
    {
        var channel = OrderSeedVolume.Pick(
            random,
            (SalesChannel.Online, 65),
            (SalesChannel.Counter, 35)
        );
        var showtime = Draw();
        var future = showtime.Seed.StartTime > c.Now;
        var combo = combos.Count > 0 && random.Next(100) < 40 ? PickCombo() : null;
        var outcome = RollOutcome(channel, future, combo is not null);
        var createdAt =
            outcome == DiscountOutcome.Pending
                ? c.Now.AddMinutes(-random.Next(1, Math.Max(2, HoldMinutes - 3)))
                : OrderSeedVolume.CreatedAt(
                    random,
                    channel,
                    showtime.Seed.StartTime,
                    c.Now,
                    HoldMinutes
                );

        var bundle = PickBundle(showtime, createdAt, future);
        var units = bundle is null ? 0 : OrderSeedVolume.Pick(random, (1, 80), (2, 20));
        var seatCount = bundle is null
            ? OrderSeedVolume.Pick(random, (1, 15), (2, 45), (3, 15), (4, 15), (5, 5), (6, 5))
            : Math.Min(
                10,
                bundle.Items.Where(i => i.TicketTypeId is not null).Sum(i => i.Quantity) * units
                    + OrderSeedVolume.Pick(random, (0, 70), (1, 20), (2, 10))
            );

        return new DiscountPlan(
            channel,
            showtime,
            createdAt,
            outcome,
            channel == SalesChannel.Online ? buyers[random.Next(buyers.Count)] : null,
            channel == SalesChannel.Counter ? staff[random.Next(staff.Count)] : null,
            bundle,
            units,
            seatCount,
            combo,
            combo is null ? 0 : OrderSeedVolume.Pick(random, (1, 60), (2, 30), (3, 10)),
            random.Next(100) < 60
        );
    }

    private BundleSnapshot? PickBundle(DiscountShowtime showtime, DateTime createdAt, bool future)
    {
        if (bundles.Count == 0 || random.Next(100) >= 35)
            return null;

        var fitting = bundles
            .Where(b =>
                BundleFits(b, showtime, createdAt)
                && (future || !b.Items.Any(i => RequiresCard(i.TicketTypeId)))
            )
            .ToList();
        return fitting.Count == 0 ? null : fitting[random.Next(fitting.Count)];
    }

    private bool RequiresCard(int? ticketTypeId) =>
        ticketTypeId is { } id
        && ticketTypes.TryGetValue(id, out var type)
        && type.RequiresCardVerification;

    private bool BundleFits(BundleSnapshot bundle, DiscountShowtime showtime, DateTime at)
    {
        if (showtime.Kind != ShowtimeKind.Regular)
            return false;
        if (bundle.ValidFrom is { } from && from > at)
            return false;
        if (bundle.ValidTo is { } to && to <= at)
            return false;
        if (
            bundle.ShowtimeIds.Count > 0
            && !bundle.ShowtimeIds.Contains(showtime.Seed.ShowtimeId)
        )
            return false;
        if (bundle.MovieIds.Count > 0 && !bundle.MovieIds.Contains(showtime.MovieId))
            return false;
        if (bundle.SeatTypeIds.Count > 0)
            return false;
        if (
            bundle.DaysOfWeek.Count > 0
            && !bundle.DaysOfWeek.Contains((int)showtime.BusinessDate.DayOfWeek)
        )
            return false;

        var localTime = TimeOnly.FromDateTime(BusinessTime.ToLocal(showtime.Seed.StartTime));
        if (
            !BundleRetailCalculator.InTimeWindow(
                localTime,
                bundle.AllowedFromTime,
                bundle.AllowedToTime
            )
        )
            return false;

        var hasTicket = false;
        foreach (var item in bundle.Items)
        {
            if (item.TicketTypeId is { } typeId)
            {
                hasTicket = true;
                if (
                    !ticketTypes.TryGetValue(typeId, out var type)
                    || TicketTypeEligibility.IneligibleReason(
                        type,
                        showtime.AgeRatingId,
                        localTime,
                        showtime.BusinessDate
                    )
                        is not null
                )
                    return false;
            }
            else if (item.ComboId is not { } comboId || !_comboById.ContainsKey(comboId))
            {
                return false;
            }
        }

        return hasTicket;
    }

    private bool ComposeBundle(Order order, IReadOnlyList<SeedTicket> tickets, DiscountPlan plan)
    {
        var bundle = plan.Bundle!;
        var pool = new Queue<SeedTicket>(tickets);
        var packagePrice = OrderPricing.RoundToDong(bundle.Price);
        var adjustments = new List<OrderPriceAdjustment>();
        for (var unit = 0; unit < plan.BundleUnits; unit++)
        {
            var unitLines = new List<OrderLine>();
            foreach (var item in bundle.Items)
            {
                if (item.TicketTypeId is { } typeId)
                {
                    for (var i = 0; i < item.Quantity; i++)
                    {
                        if (!pool.TryDequeue(out var ticket))
                            return false;

                        ApplyTicketType(ticket, ticketTypes[typeId]);
                        unitLines.Add(ticket.Line);
                    }

                    continue;
                }

                var combo = _comboById[item.ComboId!.Value];
                var line = new OrderLine
                {
                    LineType = OrderLineType.Combo,
                    ShowtimeId = plan.Showtime.Seed.ShowtimeId,
                    ComboId = combo.ComboId,
                    Quantity = item.Quantity,
                    UnitListPrice = combo.Price,
                    LockedUnitPrice = combo.Price,
                };
                order.Lines.Add(line);
                unitLines.Add(line);
            }

            var bases = unitLines.Select(l => l.LockedUnitPrice * l.Quantity).ToList();
            var discount = bases.Sum() - packagePrice;
            if (discount <= 0m)
                return false;

            adjustments.Add(
                OrderPricing.BuildAdjustment(
                    PriceAdjustmentType.PackagePrice,
                    nameof(Bundle),
                    bundle.BundleId,
                    unitLines,
                    DiscountAllocator.Allocate(discount, bases)
                )
            );
        }

        if (AdultType is { } adult)
        {
            while (pool.TryDequeue(out var rest))
                ApplyTicketType(rest, adult);
        }

        foreach (var adjustment in adjustments)
            order.PriceAdjustments.Add(adjustment);

        return true;
    }

    private static void ApplyTicketType(SeedTicket ticket, TicketTypeSnapshot type)
    {
        var price = OrderPricing.RoundToDong(ticket.Seat.Price * type.PriceMultiplier);
        ticket.Line.TicketTypeId = type.TicketTypeId;
        ticket.Line.UnitListPrice = price;
        ticket.Line.LockedUnitPrice = price;
        ticket.Line.RequiresCardPresentation = type.RequiresCardVerification;
        ticket.Line.CardCheckStatus = CardCheckRules.InitialStatus(type.RequiresCardVerification);
    }

    private void ApplyAdjustments(Order order, DiscountPlan plan, MembershipTier? tier)
    {
        var lines = order.Lines.ToList();
        var remaining = lines.Select(l => l.LockedUnitPrice * l.Quantity).ToArray();
        foreach (var allocation in order.PriceAdjustments.SelectMany(a => a.Allocations))
        {
            var index = lines.IndexOf(allocation.OrderLine);
            if (index >= 0)
                remaining[index] -= allocation.Amount;
        }

        if (tier is not null)
        {
            var ticketBases = lines
                .Select((l, i) => l.LineType == OrderLineType.Ticket ? remaining[i] : 0m)
                .ToArray();
            var amount = OrderPricing.TierDiscountAmount(ticketBases.Sum(), tier.DiscountPercent);
            if (amount > 0m)
                AddAdjustment(
                    order,
                    lines,
                    remaining,
                    PriceAdjustmentType.TierDiscount,
                    nameof(MembershipTier),
                    tier.TierId,
                    DiscountAllocator.Allocate(amount, ticketBases)
                );
        }

        if (plan.Bundle is { ExcludesPromotions: true })
            return;

        var context = new PromotionContext(
            null,
            order.Channel,
            order.Type,
            order.UserId,
            tier?.TierId,
            plan.Showtime.Seed.ShowtimeId,
            plan.Showtime.MovieId,
            plan.Showtime.ScreenTypeId,
            plan.Showtime.Kind,
            plan.CreatedAt,
            plan.Showtime.BusinessDate,
            lines.Select((l, i) => new PromotionLine(l.LineType, remaining[i])).ToList()
        );
        foreach (var applied in ResolvePromotions(plan, context))
            AddAdjustment(
                order,
                lines,
                remaining,
                PriceAdjustmentType.Promotion,
                nameof(Promotion),
                applied.Promotion.PromotionId,
                applied.LineShares.ToArray()
            );
    }

    private static void AddAdjustment(
        Order order,
        IReadOnlyList<OrderLine> lines,
        decimal[] remaining,
        PriceAdjustmentType type,
        string referenceType,
        int referenceId,
        decimal[] shares
    )
    {
        order.PriceAdjustments.Add(
            OrderPricing.BuildAdjustment(type, referenceType, referenceId, lines, shares)
        );
        for (var i = 0; i < remaining.Length; i++)
            remaining[i] -= shares[i];
    }

    private IReadOnlyList<AppliedPromotion> ResolvePromotions(
        DiscountPlan plan,
        PromotionContext context
    )
    {
        var auto = promotions.Where(p => p.Type == PromotionType.AutoApply).ToList();
        if (!plan.UseCode)
            return Evaluate(auto, context);

        var codes = promotions
            .Where(p => p.Type != PromotionType.AutoApply)
            .OrderBy(_ => random.Next())
            .ToList();
        foreach (var code in codes)
        {
            var applied = Evaluate([.. auto, code], context);
            if (applied.Any(a => a.Promotion.PromotionId == code.PromotionId))
                return applied;
        }

        return Evaluate(auto, context);
    }

    private IReadOnlyList<AppliedPromotion> Evaluate(
        IReadOnlyList<PromotionSnapshot> candidates,
        PromotionContext context
    )
    {
        var passed = candidates
            .Where(p => PromotionConditions.CheckEligibility(p, context) is null)
            .ToList();
        if (
            context.UserId is { } userId
            && firstPurchaseAt.TryGetValue(userId, out var firstAt)
            && firstAt < context.NowUtc
        )
            passed.RemoveAll(p => p.NewCustomersOnly);

        var eligible = new List<EligiblePromotion>();
        foreach (var promotion in passed)
        {
            var usage = UsageOf(promotion.PromotionId, context.UserId);
            if (PromotionConditions.CheckUsage(promotion, usage, context.UserId is not null) is null)
                eligible.Add(new EligiblePromotion(promotion, usage));
        }

        return PromotionSelector.Select(eligible, context.Lines).Applied;
    }

    private PromotionUsage UsageOf(int promotionId, int? userId)
    {
        if (!_promotionTotals.TryGetValue(promotionId, out var total))
            return PromotionUsage.None;

        var customer = userId is { } id
            ? _promotionCustomers.GetValueOrDefault((promotionId, id))
            : 0;
        return new PromotionUsage(total.Count, total.Amount, customer);
    }

    private void RegisterUsage(Order order, DiscountPlan plan)
    {
        foreach (
            var adjustment in order.PriceAdjustments.Where(a =>
                a.Type == PriceAdjustmentType.Promotion && a.ReferenceId != null && a.Amount > 0m
            )
        )
        {
            var id = adjustment.ReferenceId!.Value;
            var total = _promotionTotals.GetValueOrDefault(id);
            _promotionTotals[id] = (total.Count + 1, total.Amount + adjustment.Amount);
            if (order.UserId is { } userId)
                _promotionCustomers[(id, userId)] =
                    _promotionCustomers.GetValueOrDefault((id, userId)) + 1;
        }

        if (plan.Bundle is { DailyLimit: not null } bundle)
        {
            var key = (bundle.BundleId, plan.Showtime.BusinessDate);
            _bundleDaily[key] = _bundleDaily.GetValueOrDefault(key) + plan.BundleUnits;
        }
    }

    private void RecordView(BundleSnapshot bundle, int showtimeId, int userId, DateTime reference)
    {
        var viewedAt = reference.AddMinutes(-random.Next(1, 30));
        if (bundle.ValidFrom is { } from && viewedAt < from)
            viewedAt = from;

        _views.TryAdd((bundle.BundleId, showtimeId, userId), viewedAt);
    }

    private void AddDiscountHolds(
        Order order,
        DiscountPlan plan,
        ResourceHoldStatus status,
        DateTime at
    )
    {
        var redemptionStatus = status switch
        {
            ResourceHoldStatus.Committed => PromotionRedemptionStatus.Redeemed,
            ResourceHoldStatus.Released => PromotionRedemptionStatus.Released,
            _ => PromotionRedemptionStatus.Reserved,
        };
        foreach (
            var adjustment in order.PriceAdjustments.Where(a =>
                a.Type == PriceAdjustmentType.Promotion && a.ReferenceId != null && a.Amount > 0m
            )
        )
            c.Db.PromotionRedemptions.Add(
                new PromotionRedemption
                {
                    PromotionId = adjustment.ReferenceId!.Value,
                    Order = order,
                    UserId = order.UserId,
                    Status = redemptionStatus,
                    DiscountAmount = adjustment.Amount,
                    ReservedAt = order.CreatedAt,
                    RedeemedAt = status == ResourceHoldStatus.Committed ? at : null,
                    ReleasedAt = status == ResourceHoldStatus.Released ? at : null,
                }
            );

        if (plan.Bundle is { DailyLimit: not null } bundle)
            c.Db.BundleReservations.Add(
                new BundleReservation
                {
                    Order = order,
                    BundleId = bundle.BundleId,
                    BusinessDate = plan.Showtime.BusinessDate,
                    Quantity = plan.BundleUnits,
                    Status = status,
                    CreatedAt = order.CreatedAt,
                    ResolvedAt = status == ResourceHoldStatus.Reserved ? null : at,
                }
            );
    }

    private async Task SeedPaidAsync(
        Order order,
        IReadOnlyList<SeedTicket> tickets,
        OrderLine? comboLine,
        DiscountPlan plan,
        int sequence
    )
    {
        var paidAt = order.CreatedAt.AddMinutes(3);
        var charge = Pay(order, plan, paidAt, sequence + OrderSeedDiscount.GatewaySequenceOffset);
        var cancelled = plan.Outcome == DiscountOutcome.Cancelled;
        OrderSeedKit.IssueTickets(order, tickets, keepSeatsBooked: !cancelled);
        OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Committed, paidAt);
        AddDiscountHolds(order, plan, ResourceHoldStatus.Committed, paidAt);

        var refunded = 0m;
        if (cancelled)
        {
            var (reason, cancelledBy, performedBy) = PickCancellation(plan);
            var cancelledAt = OrderSeedVolume.CancelledAt(
                random,
                paidAt,
                plan.Showtime.Seed.StartTime,
                c.Now
            );
            var percent =
                cancelledBy == CancelledBy.Customer ? c.Settings.CancelRefundPercent : 100m;
            var amount = OrderPricing.RoundToDong(Capacity(order, charge) * percent / 100m);
            refunded = Refund(
                order,
                charge,
                amount,
                cancelledAt,
                performedBy,
                OrderSeedContext.CancelOrderNote(order.OrderCode)
            );
            OrderSeedKit.MarkCancelled(order, reason, cancelledBy, cancelledAt);
        }
        else
        {
            order.Status = OrderStatus.Confirmed;
            if (plan.Outcome == DiscountOutcome.PartialRefund && comboLine is not null)
                refunded = RefundComboUnit(order, charge, comboLine, plan, paidAt);
            else if (plan.Showtime.Seed.StartTime < c.Now && random.Next(100) < 90)
            {
                OrderSeedKit.CheckIn(
                    tickets,
                    plan.Showtime.Seed.StartTime.AddMinutes(-random.Next(5, 26))
                );
                OrderSeedKit.FulfillCombos(order);
            }

            if (
                plan.Buyer is { } buyer
                && (
                    !firstPurchaseAt.TryGetValue(buyer.UserId, out var first)
                    || order.CreatedAt < first
                )
            )
                firstPurchaseAt[buyer.UserId] = order.CreatedAt;
        }

        if (plan.Buyer is not null && refunded > 0m)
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

    private PaymentTransaction Pay(Order order, DiscountPlan plan, DateTime paidAt, int sequence)
    {
        var amount = order.FinalAmount;
        if (plan.Channel == SalesChannel.Online)
        {
            var method = OrderSeedVolume.PickGateway(random);
            var index = 0;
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

            return OrderSeedVolume.AddGatewayCharge(
                order,
                method,
                amount,
                paidAt,
                sequence,
                index,
                null,
                true
            );
        }

        var staffUserId = plan.Employee!.UserId;
        var counterMethod = OrderSeedVolume.Pick(
            random,
            (PaymentMethod.Cash, 70),
            (PaymentMethod.VNPay, 15),
            (PaymentMethod.Momo, 15)
        );
        return counterMethod == PaymentMethod.Cash
            ? OrderSeedKit.AddCashCharge(
                order,
                amount,
                OrderSeedKit.RoundUpTo(
                    amount,
                    OrderSeedVolume.Pick(random, (10_000m, 50), (50_000m, 50))
                ),
                paidAt,
                staffUserId,
                0
            )
            : OrderSeedVolume.AddGatewayCharge(
                order,
                counterMethod,
                amount,
                paidAt,
                sequence,
                0,
                staffUserId,
                true
            );
    }

    private decimal RefundComboUnit(
        Order order,
        PaymentTransaction charge,
        OrderLine comboLine,
        DiscountPlan plan,
        DateTime paidAt
    )
    {
        var latest = c.Now.AddMinutes(-1);
        var at = paidAt.AddMinutes(random.Next(20, 600));
        if (at > latest)
            at = latest;

        var amount = OrderRefundCalculator.LineRefundAmount(
            comboLine.PaidAmount,
            comboLine.Quantity,
            comboLine.RefundedQuantity,
            1,
            100m
        );
        var performedBy = plan.Channel == SalesChannel.Online ? c.AdminUserId : plan.Employee!.UserId;
        var gained = Refund(order, charge, amount, at, performedBy, null);
        if (gained <= 0m)
            return 0m;

        comboLine.RefundedAmount += gained;
        comboLine.RefundedQuantity += 1;
        return gained;
    }

    private static decimal Refund(
        Order order,
        PaymentTransaction charge,
        decimal amount,
        DateTime at,
        int? performedBy,
        string? note
    )
    {
        var total = Math.Min(Capacity(order, charge), amount);
        if (total <= 0m)
            return 0m;

        var index = order.PaymentTransactions.Count(t => t.Type == PaymentTransactionType.Refund) + 1;
        OrderSeedKit.AddRefund(order, charge, total, at, performedBy, note, index);
        return total;
    }

    private static decimal Capacity(Order order, PaymentTransaction charge) =>
        OrderRefundCalculator.NetRefundable(
            charge.Amount
                - order
                    .PaymentTransactions.Where(t =>
                        t.Type == PaymentTransactionType.Refund
                        && t.Status != PaymentStatus.Failed
                        && ReferenceEquals(t.OriginalTransaction, charge)
                    )
                    .Sum(t => t.Amount),
            charge.GatewayFee
        );

    private (CancelReason Reason, CancelledBy CancelledBy, int? PerformedBy) PickCancellation(
        DiscountPlan plan
    )
    {
        if (plan.Channel == SalesChannel.Counter)
            return (
                OrderSeedVolume.Pick(
                    random,
                    (CancelReason.CustomerChangedMind, 60),
                    (CancelReason.Other, 40)
                ),
                CancelledBy.Staff,
                plan.Employee!.UserId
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
                plan.Buyer!.UserId
            );

        return (CancelReason.Other, CancelledBy.Admin, c.AdminUserId);
    }

    private DiscountOutcome RollOutcome(SalesChannel channel, bool future, bool hasCombo)
    {
        var partial = hasCombo ? 1 : 0;
        return (channel, future) switch
        {
            (SalesChannel.Online, true) => OrderSeedVolume.Pick(
                random,
                (DiscountOutcome.Confirmed, 60),
                (DiscountOutcome.PartialRefund, 6 * partial),
                (DiscountOutcome.Cancelled, 14),
                (DiscountOutcome.Expired, 10),
                (DiscountOutcome.Pending, 10)
            ),
            (SalesChannel.Online, false) => OrderSeedVolume.Pick(
                random,
                (DiscountOutcome.Confirmed, 80),
                (DiscountOutcome.Cancelled, 10),
                (DiscountOutcome.Expired, 10)
            ),
            (_, true) => OrderSeedVolume.Pick(
                random,
                (DiscountOutcome.Confirmed, 84),
                (DiscountOutcome.PartialRefund, 4 * partial),
                (DiscountOutcome.Cancelled, 12)
            ),
            _ => OrderSeedVolume.Pick(
                random,
                (DiscountOutcome.Confirmed, 90),
                (DiscountOutcome.Cancelled, 8),
                (DiscountOutcome.Expired, 2)
            ),
        };
    }

    private Combo PickCombo() => combos[random.Next(combos.Count)];

    private DiscountShowtime Draw()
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
