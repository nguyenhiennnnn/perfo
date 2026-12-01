using Cinema.Infrastructure.Persistence.Seed.Groups;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed;

public static class DbInitializer
{
    private static readonly ISeedGroup[] Groups =
    [
        new CinemaSeedGroup(),
        new RoomCatalogSeedGroup(),
        new RoomSeedGroup(),
        new CatalogSeedGroup(),
        new PersonSeedGroup(),
        new MovieSeedGroup(),
        new MembershipTierSeedGroup(),
        new ComboSeedGroup(),
        new TicketTypeSeedGroup(),
        new StaffSeedGroup(),
        new CustomerSeedGroup(),
        new VerificationTokenSeedGroup(),
        new ReferralCodeSeedGroup(),
        new MarketingSeedGroup(),
        new ShowtimeSeedGroup(),
        new OnlineSoldOrderSeedGroup(),
        new PendingOrderSeedGroup(),
        new CounterOrderSeedGroup(),
        new CancelledOrderSeedGroup(),
        new PartialRefundOrderSeedGroup(),
        new ShowtimeCancelledOrderSeedGroup(),
        new ExtraMemberSeedGroup(),
        new ShowtimeOperationsSeedGroup(),
        new ShowtimeEventSeedGroup(),
        new ShowtimeRoomChangeSeedGroup(),
        new RoomRentalRateSeedGroup(),
        new RoomRentalRequestSeedGroup(),
        new RoomRentalPaymentSeedGroup(),
        new OrderVolumeSeedGroup(),
        new OrderVolumeSeatHoldSeedGroup(),
        new OrderDiscountSeedGroup(),
        new MembershipSeedGroup(),
        new OrderExchangeSeedGroup(),
        new ComboPickupSeedGroup(),
        new InventorySeedGroup(),
        new ExceptionalRefundSeedGroup(),
        new InvoiceSeedGroup(),
        new GiftCardSaleSeedGroup(),
        new GiftCardUsageSeedGroup(),
        new OrderConsistencySeedGroup(),
        new ReviewSurveySeedGroup(),
        new SupportRequestSeedGroup(),
        new WaitlistInterestSeedGroup(),
        new CounterShiftSeedGroup(),
        new DailyClosingSeedGroup(),
        new ReconciliationSeedGroup(),
        new LedgerAdjustmentSeedGroup(),
        new RecommendationSeedGroup(),
        new RetentionStatSeedGroup(),
        new CustomerSegmentSeedGroup(),
        new CampaignSeedGroup(),
        new CustomerAbuseSeedGroup(),
        new AuditLogSeedGroup(),
        new ImportExportJobSeedGroup(),
        new OutboxSeedGroup(),
        new SalesStatsSeedGroup(),
    ];

    public static async Task SeedAsync(
        AppDbContext db,
        ILogger logger,
        CancellationToken cancellationToken = default,
        bool seedDemoScenarios = true
    )
    {
        var context = new SeedContext(db, logger, seedDemoScenarios);

        // Advisory lock (cùng 1 connection): khi deploy, instance cũ/mới hoặc restart có thể
        // seed song song -> trùng IX_Orders_OrderCode. Chỉ cho 1 tiến trình seed tại một thời điểm.
        await db.Database.OpenConnectionAsync(cancellationToken);
        var locked = false;
        try
        {
            locked = await db.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_lock({SeedLockKey}) AS \"Value\"")
                .SingleAsync(cancellationToken);
            if (!locked)
            {
                logger.LogWarning("Another instance is seeding; skipping seed on this instance.");
                return;
            }

            foreach (var group in Groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogInformation("Seeding group {Group}...", group.Name);
                await group.SeedAsync(context, cancellationToken);
                db.ChangeTracker.Clear();
            }
        }
        finally
        {
            if (locked)
                await db.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_unlock({SeedLockKey})",
                    CancellationToken.None
                );
            await db.Database.CloseConnectionAsync();
        }
    }

    private const long SeedLockKey = 0x5045_5246_4F53_4544; // "PERFOSED"
}
