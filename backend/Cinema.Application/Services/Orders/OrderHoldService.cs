using Cinema.Application.Caching;
using Cinema.Application.DTOs.Orders;
using Cinema.Application.Interfaces.Abuse;
using Cinema.Application.Interfaces.Combos;
using Cinema.Application.Interfaces.Infrastructure;
using Cinema.Application.Interfaces.Notifications;
using Cinema.Application.Interfaces.Bundles;
using Cinema.Application.Interfaces.Orders;
using Cinema.Application.Interfaces.Showtimes;
using Cinema.Application.Interfaces.Waitlist;
using Cinema.Application.Options;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Exceptions;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cinema.Application.Services.Orders;

public class OrderHoldService(
    IAppDbContext db,
    IRealtimeNotifier realtimeNotifier,
    IEnumerable<IOrderHoldPolicy> holdPolicies,
    IOrderResourceHoldService resourceHolds,
    IComboAvailabilityService comboAvailability,
    IOrderTicketPricer ticketPricer,
    IOrderPriceCalculator priceCalculator,
    IOrderBundleComposer bundleComposer,
    IWaitlistPriorityService waitlistPriority,
    ISeatHoldLimitService holdLimits,
    ICustomerVerificationService verification,
    IShowtimeEarlyAccessService earlyAccess,
    IOptions<OrderOptions> orderOptions,
    ILogger<OrderHoldService> logger,
    IAppCache cache
) : IOrderHoldService
{
    public async Task<HoldOrderResponse> HoldSeatsAsync(
        int userId,
        HoldSeatsRequest request,
        CancellationToken cancellationToken
    )
    {
        await EnsureWithinOrderLimitsAsync(
            request.SeatIds.Count,
            request.Combos,
            cancellationToken
        );
        var slots = await db.LoadSeatSlotsAsync(request.ShowtimeId, cancellationToken);
        var gapRuleMode = await db.LoadSeatGapRuleModeAsync(cancellationToken);
        if (SeatLayoutRules.ValidateSelection(slots, request.SeatIds, gapRuleMode) is { } seatError)
            throw new BusinessRuleException(seatError);

        var order = await CreateHoldOrderAsync(
            request.ShowtimeId,
            request.SeatIds,
            request.Combos,
            holderUserId: userId,
            channel: SalesChannel.Online,
            orderUserId: userId,
            createdByEmployeeId: null,
            customerName: request.CustomerName,
            customerPhone: request.CustomerPhone,
            cancellationToken,
            ticketSelections: request.Tickets,
            acceptPriceChange: request.AcceptPriceChange,
            bundleSelections: request.Bundles
        );

        return new HoldOrderResponse(
            order.OrderId,
            order.OrderCode,
            order.Status.ToDtoStatus(),
            order.TotalAmount,
            order.DiscountAmount,
            order.FinalAmount,
            order.ExpiresAt!.Value
        );
    }

    public async Task<Order> CreateHoldOrderAsync(
        int showtimeId,
        List<int> showtimeSeatIds,
        List<ComboSelectionRequest>? comboSelections,
        int holderUserId,
        SalesChannel channel,
        int? orderUserId,
        int? createdByEmployeeId,
        string customerName,
        string? customerPhone,
        CancellationToken cancellationToken,
        IReadOnlyList<SeatTicketSelectionRequest>? ticketSelections = null,
        bool acceptPriceChange = false,
        int? counterShiftId = null,
        IReadOnlyList<BundleSelectionRequest>? bundleSelections = null
    )
    {
        var showtime =
            await db.Showtimes.FirstOrDefaultAsync(
                s => s.ShowtimeId == showtimeId,
                cancellationToken
            ) ?? throw new NotFoundException(Messages.NotFound_Showtime);
        if (showtime.Status != ShowtimeStatus.Scheduled)
            throw new BusinessRuleException(Messages.Rule_ShowtimeUnavailableForOrder);
        if (showtime.StartTime <= DateTime.UtcNow)
            throw new BusinessRuleException(Messages.Rule_ShowtimeStartedOrEnded);

        var holdSettings = await cache.GetAsync(CacheKeys.CinemaSettings, cancellationToken);

        var policy = holdPolicies.First(p => p.Channel == channel);
        policy.EnsureSalesOpen(showtime, holdSettings.StopSellingMinutesBefore);

        if (channel == SalesChannel.Online)
        {
            await verification.EnsureVerifiedAsync(holderUserId, cancellationToken);
            await earlyAccess.EnsureCanHoldAsync(showtimeId, holderUserId, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(customerName))
        {
            throw new ValidationAppException(
                Messages.Invalid_CustomerNameMissing,
                new Dictionary<string, string[]>
                {
                    ["customerName"] = [Messages.Invalid_CustomerNameRequired],
                }
            );
        }

        await policy.EnsureNoConflictingPendingAsync(
            new OrderHoldPolicyContext(showtimeId, holderUserId, createdByEmployeeId),
            cancellationToken
        );

        var comboSelectionList = await LoadComboSelectionsAsync(comboSelections, cancellationToken);
        var pricedSeats = await ticketPricer.PriceAsync(
            showtimeId,
            showtimeSeatIds,
            ticketSelections,
            acceptPriceChange,
            cancellationToken
        );
        var orderCode = await OrderCodes.GenerateUniqueAsync(
            db,
            orderOptions.Value.BookingCodeMaxAttempts,
            cancellationToken
        );

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rawNow = DateTime.UtcNow;
        var now = new DateTime(
            rawNow.Ticks - rawNow.Ticks % TimeSpan.TicksPerMicrosecond,
            DateTimeKind.Utc
        );
        var distinctSeatIds = showtimeSeatIds.Distinct().ToList();
        var holdMinutes =
            channel == SalesChannel.Online
                ? await holdLimits.EnsureWithinLimitsAsync(
                    holderUserId,
                    distinctSeatIds.Count,
                    cancellationToken
                )
                : holdSettings.HoldDurationMinutes;
        var holdUntil = now.AddMinutes(holdMinutes);
        if (holdUntil > showtime.StartTime)
            holdUntil = showtime.StartTime;

        var priorityReleasedSeatIds =
            channel == SalesChannel.Online
                ? await waitlistPriority.ConsumeAsync(
                    holderUserId,
                    showtimeId,
                    distinctSeatIds,
                    cancellationToken
                )
                : new List<int>();

        // Ghế còn ở trạng thái Held (giữ cũ của chính người này đã quá hạn, job chưa nhả): ghi Expired cho lượt giữ cũ.
        var staleSeatIds = (
            await db
                .ShowtimeSeats.AsNoTracking()
                .Where(ss =>
                    distinctSeatIds.Contains(ss.ShowtimeSeatId)
                    && ss.ShowtimeId == showtimeId
                    && ss.Status == ShowtimeSeatStatus.Held
                )
                .Select(ss => ss.ShowtimeSeatId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        var affected = await db
            .ShowtimeSeats.Where(ss =>
                distinctSeatIds.Contains(ss.ShowtimeSeatId)
                && ss.ShowtimeId == showtimeId
                && (
                    ss.Status == ShowtimeSeatStatus.Available
                    || (
                        ss.Status == ShowtimeSeatStatus.Held
                        && ss.HeldByUserId == holderUserId
                        && ss.HeldUntil != null
                        && ss.HeldUntil < now
                    )
                )
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.Status, ShowtimeSeatStatus.Held)
                        .SetProperty(x => x.HeldByUserId, holderUserId)
                        .SetProperty(x => x.HeldByOrderId, (int?)null)
                        .SetProperty(x => x.HeldUntil, holdUntil),
                cancellationToken
            );

        if (affected != distinctSeatIds.Count)
        {
            var heldSeatIds = await db
                .ShowtimeSeats.Where(ss =>
                    distinctSeatIds.Contains(ss.ShowtimeSeatId)
                    && ss.ShowtimeId == showtimeId
                    && ss.HeldByUserId == holderUserId
                    && ss.Status == ShowtimeSeatStatus.Held
                    && ss.HeldUntil == holdUntil
                )
                .Select(ss => ss.ShowtimeSeatId)
                .ToListAsync(cancellationToken);
            var conflictSeatIds = distinctSeatIds.Except(heldSeatIds).ToList();
            var hasBlockedConflict = await db.ShowtimeSeats.AnyAsync(
                ss =>
                    conflictSeatIds.Contains(ss.ShowtimeSeatId)
                    && ss.ShowtimeId == showtimeId
                    && ss.Status == ShowtimeSeatStatus.Blocked,
                cancellationToken
            );

            await transaction.RollbackAsync(cancellationToken);
            throw new SeatConflictException(
                hasBlockedConflict
                    ? Messages.Conflict_SeatsBlocked
                    : Messages.Conflict_SeatsAlreadyTaken,
                conflictSeatIds
            );
        }

        var heldSeats = await db
            .ShowtimeSeats.Where(ss =>
                distinctSeatIds.Contains(ss.ShowtimeSeatId) && ss.ShowtimeId == showtimeId
            )
            .ToListAsync(cancellationToken);

        SeatHoldEventRecorder.Stage(
            db,
            heldSeats.Where(s => staleSeatIds.Contains(s.ShowtimeSeatId)),
            showtime,
            SeatHoldEventType.Expired,
            now,
            holdSettings.OpeningTime,
            holdSettings.ClosingTime
        );
        SeatHoldEventRecorder.Stage(
            db,
            heldSeats,
            showtime,
            SeatHoldEventType.Held,
            now,
            holdSettings.OpeningTime,
            holdSettings.ClosingTime
        );

        var ticketLines = heldSeats
            .Select(seat => NewTicketLine(showtimeId, seat, pricedSeats[seat.ShowtimeSeatId]))
            .ToList();
        var comboLines = comboSelectionList.Select(x => NewComboLine(showtimeId, x)).ToList();
        var lines = ticketLines.Concat(comboLines).ToList();

        var order = new Order
        {
            OrderCode = orderCode,
            Type = OrderType.Ticket,
            Channel = channel,
            UserId = orderUserId,
            CustomerName = customerName,
            CustomerPhone = customerPhone,
            Status = OrderStatus.Pending,
            CreatedAt = now,
            ExpiresAt = holdUntil,
            CreatedByEmployeeId = createdByEmployeeId,
            CounterShiftId = counterShiftId,
        };
        foreach (var line in lines)
            order.Lines.Add(line);

        await bundleComposer.ComposeAsync(order, showtimeId, bundleSelections, cancellationToken);

        await priceCalculator.ApplyAsync(
            order,
            OrderPricingOptions.NoPromotions,
            cancellationToken
        );

        db.Orders.Add(order);
        await db.SaveChangesAsync(cancellationToken);

        await resourceHolds.ReserveAllAsync(order, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        await db
            .ShowtimeSeats.Where(ss =>
                distinctSeatIds.Contains(ss.ShowtimeSeatId) && ss.ShowtimeId == showtimeId
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.HeldByOrderId, order.OrderId),
                cancellationToken
            );
        await transaction.CommitAsync(cancellationToken);

        var leftoverReservedSeatIds = priorityReleasedSeatIds.Except(distinctSeatIds).ToList();
        if (leftoverReservedSeatIds.Count > 0)
            await realtimeNotifier.NotifySeatReleasedAsync(
                showtimeId,
                leftoverReservedSeatIds,
                cancellationToken
            );
        await realtimeNotifier.NotifySeatHeldAsync(
            showtimeId,
            distinctSeatIds,
            holderUserId,
            holdUntil,
            cancellationToken
        );
        logger.LogInformation(
            "SeatsHeld OrderId {OrderId} ShowtimeId {ShowtimeId} SeatCount {Count}",
            order.OrderId,
            showtimeId,
            distinctSeatIds.Count
        );

        return order;
    }

    public async Task<Order> CreateComboHoldOrderAsync(
        List<ComboSelectionRequest> comboSelections,
        int holderUserId,
        SalesChannel channel,
        int? orderUserId,
        int? createdByEmployeeId,
        string customerName,
        string? customerPhone,
        CancellationToken cancellationToken,
        int? counterShiftId = null,
        ComboSupplementHold? supplement = null
    )
    {
        if (comboSelections.Count == 0)
            throw new ValidationAppException(
                Messages.Validation_Combos_AtLeastOne,
                new Dictionary<string, string[]>
                {
                    ["combos"] = [Messages.Validation_Combos_AtLeastOne],
                }
            );

        await EnsureWithinOrderLimitsAsync(0, comboSelections, cancellationToken);

        if (string.IsNullOrWhiteSpace(customerName))
        {
            throw new ValidationAppException(
                Messages.Invalid_CustomerNameMissing,
                new Dictionary<string, string[]>
                {
                    ["customerName"] = [Messages.Invalid_CustomerNameRequired],
                }
            );
        }

        var holdSettings = await cache.GetAsync(CacheKeys.CinemaSettings, cancellationToken);
        var policy = holdPolicies.First(p => p.Channel == channel);
        await policy.EnsureNoConflictingPendingAsync(
            new OrderHoldPolicyContext(null, holderUserId, createdByEmployeeId),
            cancellationToken
        );

        var comboSelectionList = await LoadComboSelectionsAsync(comboSelections, cancellationToken);
        var orderCode = await OrderCodes.GenerateUniqueAsync(
            db,
            orderOptions.Value.BookingCodeMaxAttempts,
            cancellationToken
        );

        var now = DateTime.UtcNow;
        var holdUntil = now.AddMinutes(holdSettings.HoldDurationMinutes);
        if (supplement is not null && supplement.ValidUntilUtc < holdUntil)
            holdUntil = supplement.ValidUntilUtc;
        var lines = comboSelectionList.Select(x => NewComboLine(null, x)).ToList();
        if (supplement is { DiscountPercent: > 0 })
        {
            foreach (var line in lines)
                line.LockedUnitPrice = Math.Round(
                    line.UnitListPrice * (100 - supplement.DiscountPercent) / 100m,
                    0,
                    MidpointRounding.AwayFromZero
                );
        }
        var totalAmount = OrderPricing.TotalAmount(lines);
        foreach (var line in lines)
            line.PaidAmount = line.LockedUnitPrice * line.Quantity;

        var order = new Order
        {
            OrderCode = orderCode,
            Type = supplement is null ? OrderType.Combo : OrderType.Supplement,
            OriginalOrderId = supplement?.OriginalOrderId,
            Channel = channel,
            UserId = orderUserId,
            CustomerName = customerName,
            CustomerPhone = customerPhone,
            Status = OrderStatus.Pending,
            CreatedAt = now,
            ExpiresAt = holdUntil,
            CreatedByEmployeeId = createdByEmployeeId,
            CounterShiftId = counterShiftId,
            TotalAmount = totalAmount,
            DiscountAmount = 0m,
            FinalAmount = totalAmount,
        };
        foreach (var line in lines)
            order.Lines.Add(line);

        await db.InTransactionAsync(
            async () =>
            {
                db.Orders.Add(order);
                await db.SaveChangesAsync(cancellationToken);
                await resourceHolds.ReserveAllAsync(order, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            },
            cancellationToken
        );

        logger.LogInformation(
            "ComboOrderCreated OrderId {OrderId} Channel {Channel} LineCount {Count}",
            order.OrderId,
            channel,
            lines.Count
        );
        return order;
    }

    public async Task EnsureWithinOrderLimitsAsync(
        int seatCount,
        List<ComboSelectionRequest>? combos,
        CancellationToken cancellationToken
    )
    {
        var limits = await cache.GetAsync(CacheKeys.CinemaSettings, cancellationToken);
        var maxSeats = limits.MaxSeatsPerBooking;
        var maxCombo = limits.MaxComboQuantity;

        if (seatCount > maxSeats)
        {
            var message = string.Format(Messages.Validation_Seats_MaxPerOrder, maxSeats);
            throw new ValidationAppException(
                message,
                new Dictionary<string, string[]> { ["seatIds"] = [message] }
            );
        }

        if (combos is { Count: > 0 } && combos.Any(c => c.Quantity > maxCombo))
        {
            var message = string.Format(Messages.Validation_Quantity_Max, maxCombo);
            throw new ValidationAppException(
                message,
                new Dictionary<string, string[]> { ["combos"] = [message] }
            );
        }
    }

    private static OrderLine NewTicketLine(
        int showtimeId,
        ShowtimeSeat seat,
        PricedTicketSeat priced
    ) =>
        new()
        {
            LineType = OrderLineType.Ticket,
            ShowtimeId = showtimeId,
            ShowtimeSeatId = seat.ShowtimeSeatId,
            TicketTypeId = priced.TicketTypeId,
            RequiresCardPresentation = priced.RequiresCardPresentation,
            CardCheckStatus = CardCheckRules.InitialStatus(priced.RequiresCardPresentation),
            Quantity = 1,
            UnitListPrice = priced.ListPrice,
            LockedUnitPrice = priced.ListPrice,
        };

    private static OrderLine NewComboLine(int? showtimeId, (Combo Combo, int Quantity) selection) =>
        new()
        {
            LineType = OrderLineType.Combo,
            ShowtimeId = showtimeId,
            ComboId = selection.Combo.ComboId,
            Quantity = selection.Quantity,
            UnitListPrice = selection.Combo.Price,
            LockedUnitPrice = selection.Combo.Price,
        };

    private async Task<List<(Combo Combo, int Quantity)>> LoadComboSelectionsAsync(
        List<ComboSelectionRequest>? comboSelections,
        CancellationToken cancellationToken
    )
    {
        var result = new List<(Combo Combo, int Quantity)>();
        if (comboSelections is null || comboSelections.Count == 0)
            return result;

        var comboIds = comboSelections.Select(c => c.ComboId).Distinct().ToList();
        var combos = await db
            .Combos.AsNoTracking()
            .Where(c => comboIds.Contains(c.ComboId) && c.IsActive)
            .ToListAsync(cancellationToken);
        if (combos.Count != comboIds.Count)
            throw new ValidationAppException(
                Messages.Invalid_ComboIdsUnavailable,
                new Dictionary<string, string[]>
                {
                    ["combos"] = [Messages.Invalid_ComboIdUnavailable],
                }
            );

        var lookup = combos.ToDictionary(c => c.ComboId);
        foreach (var selection in comboSelections)
            result.Add((lookup[selection.ComboId], selection.Quantity));

        await comboAvailability.EnsureAvailableAsync(
            [.. result.Select(r => (r.Combo.ComboId, r.Quantity))],
            cancellationToken
        );
        return result;
    }
}
