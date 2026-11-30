using Cinema.Application.Services.Audit;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class AuditLogSeedGroup : ISeedGroup
{
    private const int SpanDays = 45;
    private const int PerSpec = 2;
    private const int MaxIds = 6;
    private const string CancelledOrderPool = "Order:Cancelled";
    private const string RefundPool = "PaymentTransaction:Refund";
    private const string ChargePool = "PaymentTransaction:Charge";
    private const string ClosedDayPool = "DailyClosing:Closed";

    private enum Who
    {
        Admin,
        Manager,
        ShiftLead,
        Employee,
        System,
    }

    private sealed record Spec(
        string EntityType,
        string Action,
        Who Actor,
        object? Before,
        object? After,
        string? Pool = null
    );

    private static readonly Spec[] Specs =
    [
        new(AuditEntityTypes.CinemaSettings, AuditActions.Update, Who.Admin, new { holdMinutes = 10, openingTime = "08:00" }, new { holdMinutes = 15, openingTime = "08:00" }),
        new(AuditEntityTypes.CinemaSettings, AuditActions.Update, Who.Manager, new { closingTime = "23:00" }, new { closingTime = "23:30" }),
        new(AuditEntityTypes.MembershipTier, AuditActions.Update, Who.Admin, new { discountPercent = 3, minPoints = 500 }, new { discountPercent = 5, minPoints = 500 }),
        new(AuditEntityTypes.TicketType, AuditActions.Create, Who.Admin, null, new { name = "Vé học sinh sinh viên", priceDelta = -10000, isActive = true }),
        new(AuditEntityTypes.TicketType, AuditActions.Update, Who.Manager, new { priceDelta = -10000, isActive = true }, new { priceDelta = -15000, isActive = true }),
        new(AuditEntityTypes.TicketType, AuditActions.Delete, Who.Admin, new { name = "Vé khuyến mãi tháng", isActive = false }, null),
        new(AuditEntityTypes.PricingRule, AuditActions.Create, Who.Admin, null, new { name = "Phụ thu cuối tuần", multiplier = 1.15, isActive = true }),
        new(AuditEntityTypes.PricingRule, AuditActions.Update, Who.Admin, new { multiplier = 1.15, isActive = true }, new { multiplier = 1.2, isActive = true }),
        new(AuditEntityTypes.SpecialDay, AuditActions.Create, Who.Admin, null, new { name = "Ngày lễ", multiplier = 1.25 }),
        new(AuditEntityTypes.SpecialDay, AuditActions.Delete, Who.Manager, new { name = "Ngày thử nghiệm", multiplier = 1.0 }, null),
        new(AuditEntityTypes.Promotion, AuditActions.Create, Who.Manager, null, new { code = "SEED-WELCOME", discountPercent = 10, isActive = true }),
        new(AuditEntityTypes.Promotion, AuditActions.Update, Who.Admin, new { isActive = true, usageLimit = 500 }, new { isActive = false, usageLimit = 500 }),
        new(AuditEntityTypes.Promotion, AuditActions.Delete, Who.Admin, new { code = "SEED-OLD", isActive = false }, null),
        new(AuditEntityTypes.Bundle, AuditActions.Update, Who.Manager, new { price = 189000, isActive = true }, new { price = 179000, isActive = true }),
        new(AuditEntityTypes.MembershipPlan, AuditActions.Update, Who.Admin, new { price = 299000, freeTicketsPerMonth = 2 }, new { price = 329000, freeTicketsPerMonth = 2 }),
        new(AuditEntityTypes.InventoryItem, AuditActions.Create, Who.Manager, null, new { name = "Bắp rang bơ nguyên liệu", unit = "kg", minStock = 20 }),
        new(AuditEntityTypes.InventoryItem, AuditActions.Update, Who.Manager, new { minStock = 20 }, new { minStock = 30 }),
        new(AuditEntityTypes.ComboRecipe, AuditActions.Update, Who.Admin, new { quantityPerCombo = 0.12 }, new { quantityPerCombo = 0.15 }),
        new(AuditEntityTypes.StockReceipt, AuditActions.Create, Who.Manager, null, new { status = "Confirmed", lineCount = 4 }),
        new(AuditEntityTypes.StocktakeSheet, AuditActions.Create, Who.ShiftLead, null, new { status = "Draft", lineCount = 12 }),
        new(AuditEntityTypes.StocktakeSheet, AuditActions.Update, Who.Manager, new { status = "Draft" }, new { status = "Confirmed" }),
        new(AuditEntityTypes.WasteSheet, AuditActions.Create, Who.ShiftLead, null, new { status = "Confirmed", reason = "Expired", lineCount = 3 }),
        new(AuditEntityTypes.Showtime, AuditActions.Create, Who.Admin, null, new { status = "Scheduled", basePrice = 90000 }),
        new(AuditEntityTypes.Showtime, AuditActions.Update, Who.Manager, new { basePrice = 90000 }, new { basePrice = 95000 }),
        new(AuditEntityTypes.Showtime, AuditActions.ChangeRoom, Who.Admin, new { roomName = "Phòng 1" }, new { roomName = "Phòng 3" }),
        new(AuditEntityTypes.ShowtimeEvent, AuditActions.Update, Who.Admin, new { ticketQuota = 100, giftEnabled = false }, new { ticketQuota = 120, giftEnabled = true }),
        new(AuditEntityTypes.RoomClosure, AuditActions.Create, Who.Manager, null, new { reason = "Bảo trì máy chiếu", status = "Active" }),
        new(AuditEntityTypes.RoomClosure, AuditActions.Delete, Who.Admin, new { reason = "Vệ sinh định kỳ", status = "Active" }, null),
        new(AuditEntityTypes.SeatBlock, AuditActions.Create, Who.ShiftLead, null, new { reason = "Ghế hỏng", seatCount = 2 }),
        new(AuditEntityTypes.SeatBlock, AuditActions.Delete, Who.Manager, new { reason = "Ghế hỏng", seatCount = 2 }, null),
        new(AuditEntityTypes.Order, AuditActions.Cancel, Who.Employee, new { status = "Confirmed" }, new { status = "Cancelled", reason = "CustomerChangedMind" }, CancelledOrderPool),
        new(AuditEntityTypes.Order, AuditActions.Cancel, Who.Admin, new { status = "Confirmed" }, new { status = "Cancelled", reason = "ShowtimeCancelled" }, CancelledOrderPool),
        new(AuditEntityTypes.Order, AuditActions.ResendTicketEmail, Who.Employee, null, new { channel = "Email", result = "Sent" }),
        new(AuditEntityTypes.Order, AuditActions.IssueExchangeCredit, Who.Admin, null, new { creditAmount = 90000 }),
        new(AuditEntityTypes.Order, AuditActions.ExchangeCashRefund, Who.Manager, null, new { refundAmount = 25000 }),
        new(AuditEntityTypes.Order, AuditActions.CompleteOrderExchange, Who.Employee, new { status = "Confirmed" }, new { status = "Confirmed", exchanged = true }),
        new(AuditEntityTypes.OrderLine, AuditActions.Update, Who.Employee, new { seatLabel = "C4" }, new { seatLabel = "C6" }),
        new(AuditEntityTypes.PaymentTransaction, AuditActions.ManualRefund, Who.Admin, new { status = "Success", refundedAmount = 0 }, new { status = "Success", refundedAmount = 90000 }, RefundPool),
        new(AuditEntityTypes.PaymentTransaction, AuditActions.CardNotPresented, Who.Employee, null, new { method = "Card", note = "CardNotPresented" }, ChargePool),
        new(AuditEntityTypes.RoomChangeRefundDue, AuditActions.Update, Who.Manager, new { status = "Pending" }, new { status = "Refunded" }),
        new(AuditEntityTypes.ReconciliationItem, AuditActions.Update, Who.Admin, new { status = "Unmatched" }, new { status = "Matched" }),
        new(AuditEntityTypes.CounterShift, AuditActions.OpenShift, Who.Employee, null, new { openingCash = 2000000 }),
        new(AuditEntityTypes.CounterShift, AuditActions.CloseShift, Who.Employee, new { status = "Open" }, new { status = "Closed", countedCash = 6350000 }),
        new(AuditEntityTypes.CounterShift, AuditActions.AdminCloseShift, Who.Admin, new { status = "Open" }, new { status = "Closed" }),
        new(AuditEntityTypes.CounterShift, AuditActions.ShiftVariance, Who.ShiftLead, new { variance = 0 }, new { variance = -50000 }),
        new(AuditEntityTypes.DailyClosing, AuditActions.CloseDay, Who.Admin, new { status = "Open" }, new { status = "Closed" }, ClosedDayPool),
        new(AuditEntityTypes.LedgerAdjustment, AuditActions.CreateLedgerAdjustment, Who.Admin, null, new { type = "Manual", ticketRevenueDelta = -30000 }),
        new(AuditEntityTypes.InvoiceRequest, AuditActions.IssueInvoice, Who.Admin, new { status = "Pending" }, new { status = "Issued" }),
        new(AuditEntityTypes.InvoiceRequest, AuditActions.RejectInvoice, Who.Manager, new { status = "Pending" }, new { status = "Rejected" }),
        new(AuditEntityTypes.InvoiceRequest, AuditActions.ReplaceInvoiceFile, Who.Admin, new { fileVersion = 1 }, new { fileVersion = 2 }),
        new(AuditEntityTypes.InvoiceRequest, AuditActions.FlagInvoiceAdjustment, Who.Manager, new { adjustmentFlag = false }, new { adjustmentFlag = true }),
        new(AuditEntityTypes.InvoiceRequest, AuditActions.ResolveInvoiceAdjustment, Who.Admin, new { adjustmentFlag = true }, new { adjustmentFlag = false }),
        new(AuditEntityTypes.GiftCard, AuditActions.CancelGiftCard, Who.Admin, new { status = "Active", balance = 200000 }, new { status = "Cancelled", balance = 0 }),
        new(AuditEntityTypes.LoyaltyAccount, AuditActions.AdjustLoyaltyPoints, Who.Manager, new { points = 320 }, new { points = 370 }),
        new(AuditEntityTypes.LoyaltyReward, AuditActions.Create, Who.Admin, null, new { name = "Voucher bắp nước", pointCost = 150 }),
        new(AuditEntityTypes.LoyaltyReward, AuditActions.Update, Who.Admin, new { pointCost = 150 }, new { pointCost = 180 }),
        new(AuditEntityTypes.LoyaltyChallenge, AuditActions.Update, Who.Admin, new { targetCount = 3, bonusPoints = 50 }, new { targetCount = 4, bonusPoints = 80 }),
        new(AuditEntityTypes.CustomerSegment, AuditActions.Create, Who.Admin, null, new { name = "Khách xem phim cuối tuần", isActive = true }),
        new(AuditEntityTypes.CustomerSegment, AuditActions.Update, Who.Manager, new { isActive = true }, new { isActive = false }),
        new(AuditEntityTypes.CustomerSegment, AuditActions.RevealSegmentCustomers, Who.Admin, null, new { revealedCount = 25 }),
        new(AuditEntityTypes.Campaign, AuditActions.Create, Who.Manager, null, new { status = "Draft", channel = "Email" }),
        new(AuditEntityTypes.Campaign, AuditActions.Update, Who.Manager, new { subject = "Ưu đãi cuối tuần" }, new { subject = "Ưu đãi cuối tuần - giảm 20%" }),
        new(AuditEntityTypes.Campaign, AuditActions.SendCampaignTest, Who.Manager, null, new { recipients = 1 }),
        new(AuditEntityTypes.Campaign, AuditActions.RevealCampaignRecipients, Who.Admin, null, new { revealedCount = 40 }),
        new(AuditEntityTypes.Campaign, AuditActions.StartCampaign, Who.System, new { status = "Scheduled" }, new { status = "Running" }),
        new(AuditEntityTypes.Campaign, AuditActions.CompleteCampaign, Who.System, new { status = "Running" }, new { status = "Completed" }),
        new(AuditEntityTypes.Campaign, AuditActions.ReturnCampaignToDraft, Who.Manager, new { status = "Scheduled" }, new { status = "Draft" }),
        new(AuditEntityTypes.SupportRequest, AuditActions.AssignSupportRequest, Who.Manager, new { assigneeId = (int?)null }, new { assigneeId = 1 }),
        new(AuditEntityTypes.SupportRequest, AuditActions.ChangeSupportRequestStatus, Who.Employee, new { status = "Open" }, new { status = "InProgress" }),
        new(AuditEntityTypes.SupportRequest, AuditActions.IssueSupportApologyCode, Who.Manager, null, new { discountPercent = 15, validDays = 30 }),
        new(AuditEntityTypes.ExceptionalRefundProposal, AuditActions.ProposeExceptionalRefund, Who.ShiftLead, null, new { status = "Pending", amount = 180000 }),
        new(AuditEntityTypes.ExceptionalRefundProposal, AuditActions.ApproveExceptionalRefund, Who.Admin, new { status = "Pending" }, new { status = "Approved" }),
        new(AuditEntityTypes.ExceptionalRefundProposal, AuditActions.RejectExceptionalRefund, Who.Admin, new { status = "Pending" }, new { status = "Rejected" }),
        new(AuditEntityTypes.CustomerRestriction, AuditActions.RestrictCustomer, Who.Admin, null, new { type = "BookingBlocked", isActive = true }),
        new(AuditEntityTypes.CustomerRestriction, AuditActions.LiftCustomerRestriction, Who.Manager, new { isActive = true }, new { isActive = false }),
        new(AuditEntityTypes.RoomRentalRate, AuditActions.Update, Who.Admin, new { hourlyRate = 1200000 }, new { hourlyRate = 1350000 }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.ChangeRoomRentalRequestStatus, Who.Manager, new { status = "New" }, new { status = "Quoted" }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.CreateRoomRentalShowtime, Who.Admin, null, new { status = "Scheduled" }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.CreateRoomRentalOrder, Who.Admin, null, new { status = "Confirmed" }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.RecordRoomRentalBankTransfer, Who.Manager, null, new { amount = 3500000, method = "BankTransfer" }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.RecognizeRoomRentalRevenue, Who.System, null, new { recognizedAmount = 3500000 }),
        new(AuditEntityTypes.RoomRentalRequest, AuditActions.CancelRoomRentalRequest, Who.Admin, new { status = "Quoted" }, new { status = "Cancelled" }),
        new(AuditEntityTypes.RoomRentalQuote, AuditActions.CreateRoomRentalQuoteVersion, Who.Manager, null, new { versionNumber = 2 }),
        new(AuditEntityTypes.RoomRentalQuote, AuditActions.SendRoomRentalQuote, Who.Manager, new { status = "Draft" }, new { status = "Sent" }),
        new(AuditEntityTypes.RoomRentalQuote, AuditActions.AcceptRoomRentalQuote, Who.Admin, new { status = "Sent" }, new { status = "Accepted" }),
        new(AuditEntityTypes.RoomRentalQuote, AuditActions.DeclineRoomRentalQuote, Who.Manager, new { status = "Sent" }, new { status = "Declined" }),
        new(AuditEntityTypes.RoomRentalQuote, AuditActions.ExpireRoomRentalQuote, Who.System, new { status = "Sent" }, new { status = "Expired" }),
        new(AuditEntityTypes.MembershipSubscription, AuditActions.RecognizeMembershipRevenue, Who.System, null, new { recognizedAmount = 54833 }),
        new(AuditEntityTypes.MembershipSubscription, AuditActions.RefundMembershipSubscription, Who.Admin, new { status = "Active" }, new { status = "Refunded" }),
    ];

    public string Name => "audit-logs";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var actors = await LoadActorsAsync(db, cancellationToken);
        if (!actors.TryGetValue(Who.Admin, out var adminId) || adminId is null)
            return;

        var pools = await LoadPoolsAsync(db, cancellationToken);
        var existing = await db
            .AuditLogs.AsNoTracking()
            .Select(a => new
            {
                a.EntityType,
                a.EntityId,
                a.Action,
                a.ActorUserId,
            })
            .ToListAsync(cancellationToken);
        var taken = existing
            .Select(a => KeyOf(a.EntityType, a.EntityId, a.Action, a.ActorUserId))
            .ToHashSet();

        var now = DateTime.UtcNow;
        var rows = new List<AuditLog>();
        for (var i = 0; i < Specs.Length; i++)
        {
            var spec = Specs[i];
            if (!pools.TryGetValue(spec.Pool ?? spec.EntityType, out var ids) || ids.Count == 0)
                continue;

            int? actorId = spec.Actor == Who.System ? null : actors.GetValueOrDefault(spec.Actor) ?? adminId;
            for (var k = 0; k < PerSpec; k++)
            {
                var entityId = ids[(i + k) % ids.Count].ToString();
                if (!taken.Add(KeyOf(spec.EntityType, entityId, spec.Action, actorId)))
                    continue;

                rows.Add(
                    new AuditLog
                    {
                        OccurredAt = OccurredAt(now, i, k),
                        ActorUserId = actorId,
                        Action = spec.Action,
                        EntityType = spec.EntityType,
                        EntityId = entityId,
                        BeforeJson = spec.Before is null ? null : AuditJson.Serialize(spec.Before),
                        AfterJson = spec.After is null ? null : AuditJson.Serialize(spec.After),
                    }
                );
            }
        }

        if (rows.Count == 0)
            return;

        db.AuditLogs.AddRange(rows.OrderBy(r => r.OccurredAt));
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Count} audit logs ({EntityTypes} entity types, {Actions} actions, {Actors} actors).",
            rows.Count,
            rows.Select(r => r.EntityType).Distinct().Count(),
            rows.Select(r => r.Action).Distinct().Count(),
            rows.Select(r => r.ActorUserId).Distinct().Count()
        );
    }

    private static string KeyOf(string entityType, string entityId, string action, int? actorId) =>
        $"{entityType}|{entityId}|{action}|{actorId?.ToString() ?? "-"}";

    private static DateTime OccurredAt(DateTime now, int index, int slot)
    {
        var daysAgo = SeedHash.Of(index, slot, 41) % SpanDays;
        var hour = 1 + SeedHash.Of(index, slot, 42) % 14;
        var minute = SeedHash.Of(index, slot, 43) % 60;
        var at = now.Date.AddDays(-daysAgo).AddHours(hour).AddMinutes(minute);
        return at > now.AddMinutes(-1) ? at.AddDays(-1) : at;
    }

    private static async Task<Dictionary<Who, int?>> LoadActorsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var emails = new[]
        {
            SeedEmails.Admin,
            SeedEmails.Manager,
            SeedEmails.ShiftLead,
            SeedEmails.Employee,
        };
        var users = await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email))
            .Select(u => new { u.Email, u.UserId })
            .ToListAsync(cancellationToken);

        int? Find(string email) => users.Where(u => u.Email == email).Select(u => (int?)u.UserId).FirstOrDefault();

        return new Dictionary<Who, int?>
        {
            [Who.Admin] = Find(SeedEmails.Admin),
            [Who.Manager] = Find(SeedEmails.Manager),
            [Who.ShiftLead] = Find(SeedEmails.ShiftLead),
            [Who.Employee] = Find(SeedEmails.Employee),
        };
    }

    private static async Task<Dictionary<string, List<int>>> LoadPoolsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var pools = new Dictionary<string, List<int>>();

        async Task Add(string pool, IQueryable<int> ids) =>
            pools[pool] = await ids.OrderBy(i => i).Take(MaxIds).ToListAsync(cancellationToken);

        await Add(AuditEntityTypes.CinemaSettings, db.CinemaSettings.Select(x => x.Id));
        await Add(AuditEntityTypes.MembershipTier, db.MembershipTiers.Select(x => x.TierId));
        await Add(AuditEntityTypes.TicketType, db.TicketTypes.Select(x => x.TicketTypeId));
        await Add(AuditEntityTypes.PricingRule, db.PricingRules.Select(x => x.PricingRuleId));
        await Add(AuditEntityTypes.SpecialDay, db.SpecialDays.Select(x => x.SpecialDayId));
        await Add(AuditEntityTypes.Promotion, db.Promotions.Select(x => x.PromotionId));
        await Add(AuditEntityTypes.Bundle, db.Bundles.Select(x => x.BundleId));
        await Add(AuditEntityTypes.MembershipPlan, db.MembershipPlans.Select(x => x.MembershipPlanId));
        await Add(
            AuditEntityTypes.MembershipSubscription,
            db.MembershipSubscriptions.Select(x => x.MembershipSubscriptionId)
        );
        await Add(AuditEntityTypes.InventoryItem, db.InventoryItems.Select(x => x.InventoryItemId));
        await Add(AuditEntityTypes.ComboRecipe, db.ComboRecipes.Select(x => x.ComboRecipeId));
        await Add(AuditEntityTypes.StockReceipt, db.StockReceipts.Select(x => x.StockReceiptId));
        await Add(AuditEntityTypes.StocktakeSheet, db.StocktakeSheets.Select(x => x.StocktakeSheetId));
        await Add(AuditEntityTypes.WasteSheet, db.WasteSheets.Select(x => x.WasteSheetId));
        await Add(AuditEntityTypes.Order, db.Orders.Select(x => x.OrderId));
        await Add(
            CancelledOrderPool,
            db.Orders.Where(x => x.Status == OrderStatus.Cancelled).Select(x => x.OrderId)
        );
        await Add(AuditEntityTypes.OrderLine, db.OrderLines.Select(x => x.OrderLineId));
        await Add(AuditEntityTypes.Showtime, db.Showtimes.Select(x => x.ShowtimeId));
        await Add(AuditEntityTypes.ShowtimeEvent, db.ShowtimeEventSettings.Select(x => x.ShowtimeId));
        await Add(AuditEntityTypes.RoomClosure, db.RoomClosures.Select(x => x.RoomClosureId));
        await Add(AuditEntityTypes.SeatBlock, db.SeatBlocks.Select(x => x.SeatBlockId));
        await Add(
            AuditEntityTypes.PaymentTransaction,
            db.PaymentTransactions.Select(x => x.PaymentTransactionId)
        );
        await Add(
            RefundPool,
            db.PaymentTransactions
                .Where(x => x.Type == PaymentTransactionType.Refund && x.Status == PaymentStatus.Success)
                .Select(x => x.PaymentTransactionId)
        );
        await Add(
            ChargePool,
            db.PaymentTransactions
                .Where(x => x.Type == PaymentTransactionType.Charge && x.Status == PaymentStatus.Success)
                .Select(x => x.PaymentTransactionId)
        );
        await Add(
            AuditEntityTypes.RoomChangeRefundDue,
            db.RoomChangeRefundDues.Select(x => x.RoomChangeRefundDueId)
        );
        await Add(
            AuditEntityTypes.ReconciliationItem,
            db.ReconciliationItems.Select(x => x.ReconciliationItemId)
        );
        await Add(AuditEntityTypes.CounterShift, db.CounterShifts.Select(x => x.CounterShiftId));
        await Add(AuditEntityTypes.DailyClosing, db.DailyClosings.Select(x => x.DailyClosingId));
        await Add(
            ClosedDayPool,
            db.DailyClosings
                .Where(x => x.Status == DailyClosingStatus.Closed)
                .Select(x => x.DailyClosingId)
        );
        await Add(AuditEntityTypes.LedgerAdjustment, db.LedgerAdjustments.Select(x => x.LedgerAdjustmentId));
        await Add(AuditEntityTypes.InvoiceRequest, db.InvoiceRequests.Select(x => x.InvoiceRequestId));
        await Add(AuditEntityTypes.GiftCard, db.GiftCards.Select(x => x.GiftCardId));
        await Add(AuditEntityTypes.LoyaltyAccount, db.CustomerProfiles.Select(x => x.UserId));
        await Add(AuditEntityTypes.LoyaltyReward, db.LoyaltyRewards.Select(x => x.RewardId));
        await Add(AuditEntityTypes.LoyaltyChallenge, db.LoyaltyChallenges.Select(x => x.ChallengeId));
        await Add(AuditEntityTypes.CustomerSegment, db.CustomerSegments.Select(x => x.SegmentId));
        await Add(AuditEntityTypes.Campaign, db.Campaigns.Select(x => x.CampaignId));
        await Add(AuditEntityTypes.SupportRequest, db.SupportRequests.Select(x => x.SupportRequestId));
        await Add(
            AuditEntityTypes.ExceptionalRefundProposal,
            db.ExceptionalRefundProposals.Select(x => x.ExceptionalRefundProposalId)
        );
        await Add(
            AuditEntityTypes.CustomerRestriction,
            db.CustomerRestrictions.Select(x => x.CustomerRestrictionId)
        );
        await Add(
            AuditEntityTypes.RoomRentalRequest,
            db.RoomRentalRequests.Select(x => x.RoomRentalRequestId)
        );
        await Add(AuditEntityTypes.RoomRentalRate, db.RoomRentalRates.Select(x => x.RoomRentalRateId));
        await Add(AuditEntityTypes.RoomRentalQuote, db.RoomRentalQuotes.Select(x => x.RoomRentalQuoteId));

        return pools;
    }
}
