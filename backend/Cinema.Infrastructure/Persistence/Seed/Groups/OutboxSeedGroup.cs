using System.Text.Json;
using Cinema.Application.Events;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class OutboxSeedGroup : ISeedGroup
{
    private const int WindowDays = 12;
    private const int MaxAttempts = 5;
    private const int LegacyEvery = 25;
    private const string LegacyHandler = "LegacyOrderNotificationHandler";
    private const string TimeoutError = "The operation has timed out.";
    private static readonly int[] RetryDelaysSeconds = [30, 120, 600, 1800];

    private sealed record Seeded(string EventType, int Key, IBusinessEvent Event, DateTime CreatedAt);

    private static readonly Dictionary<string, string> KeyProperties = new()
    {
        [nameof(OrderConfirmed)] = nameof(OrderConfirmed.OrderId),
        [nameof(OrderCancelled)] = nameof(OrderCancelled.OrderId),
        [nameof(OrderRefunded)] = nameof(OrderRefunded.RefundTransactionId),
        [nameof(OrderExchanged)] = nameof(OrderExchanged.ExchangeOrderId),
        [nameof(DailyClosed)] = nameof(DailyClosed.DailyClosingId),
        [nameof(ShowtimeEnded)] = nameof(ShowtimeEnded.ShowtimeId),
        [nameof(ShowtimeOpened)] = nameof(ShowtimeOpened.ShowtimeId),
        [nameof(ShowtimeRoomChanged)] = nameof(ShowtimeRoomChanged.ShowtimeRoomChangeId),
        [nameof(TicketCheckedIn)] = nameof(TicketCheckedIn.OrderLineId),
        [nameof(ReviewChanged)] = nameof(ReviewChanged.ReviewId),
        [nameof(GiftCardSent)] = nameof(GiftCardSent.GiftCardId),
    };

    private static readonly Dictionary<string, string[]> Handlers = new()
    {
        [nameof(OrderConfirmed)] =
        [
            "OrderConfirmedEmailHandler",
            "ReferralRewardHandler",
            "TasteProfileOrderConfirmedHandler",
            "RoomRentalShowtimeProvisionHandler",
            "SalesStatsOrderChangedHandler",
        ],
        [nameof(OrderCancelled)] =
        [
            "OrderCancelledEmailHandler",
            "ShowtimeCancelledEmailHandler",
            "SupplementOrderCancelledReminderHandler",
            "LedgerAdjustmentEventHandler",
            "SalesStatsOrderChangedHandler",
        ],
        [nameof(OrderRefunded)] =
        [
            "ShowtimeRefundedEmailHandler",
            "LedgerAdjustmentEventHandler",
            "SalesStatsOrderChangedHandler",
            "InvoiceRefundAdjustmentHandler",
        ],
        [nameof(OrderExchanged)] =
        [
            "OrderExchangedEmailHandler",
            "SupplementOrderExchangedReminderHandler",
            "LedgerAdjustmentEventHandler",
            "SalesStatsOrderChangedHandler",
        ],
        [nameof(DailyClosed)] = ["DailyClosingReportEmailHandler"],
        [nameof(ShowtimeEnded)] = ["SalesStatsShowtimeChangedHandler"],
        [nameof(ShowtimeOpened)] = ["MovieInterestShowtimeOpenedHandler"],
        [nameof(ShowtimeRoomChanged)] =
        [
            "ShowtimeRoomChangedEmailHandler",
            "SalesStatsShowtimeChangedHandler",
        ],
        [nameof(TicketCheckedIn)] =
        [
            "LoyaltyChallengeCheckInHandler",
            "TasteProfileTicketCheckedInHandler",
        ],
        [nameof(ReviewChanged)] = ["TasteProfileReviewChangedHandler"],
        [nameof(GiftCardSent)] = ["GiftCardRecipientEmailHandler", "GiftCardPurchaserEmailHandler"],
    };

    public string Name => "outbox";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = DateTime.UtcNow;
        var since = now.AddDays(-WindowDays);

        var candidates = await LoadCandidatesAsync(db, since, now, cancellationToken);
        if (candidates.Count == 0)
            return;

        var taken = await LoadTakenKeysAsync(db, since.AddDays(-2), cancellationToken);
        var messages = new List<OutboxMessage>();
        var sequence = 0;
        foreach (var candidate in candidates.OrderBy(c => c.CreatedAt))
        {
            if (!taken.Add((candidate.EventType, candidate.Key)))
                continue;

            var descriptor = BusinessEventCatalog.Find(candidate.EventType);
            if (descriptor is null || !Handlers.TryGetValue(candidate.EventType, out var handlers))
                continue;

            sequence++;
            var names = handlers.ToList();
            if (candidate.EventType == nameof(OrderConfirmed) && sequence % LegacyEvery == 0)
                names.Add(LegacyHandler);

            messages.Add(
                new OutboxMessage
                {
                    EventType = candidate.EventType,
                    Payload = descriptor.Serialize(candidate.Event),
                    OccurredAt = candidate.Event.OccurredAt,
                    CreatedAt = candidate.CreatedAt,
                    Deliveries =
                    [
                        .. names.Select(
                            (name, index) => BuildDelivery(candidate, name, index, sequence)
                        ),
                    ],
                }
            );
        }

        if (messages.Count == 0)
            return;

        db.OutboxMessages.AddRange(messages);
        await db.SaveChangesAsync(cancellationToken);

        var deliveries = messages.SelectMany(m => m.Deliveries).ToList();
        context.Logger.LogInformation(
            "Seeded {Messages} outbox messages ({Types} event types) with {Deliveries} deliveries (processed {Processed}, failed {Failed}).",
            messages.Count,
            messages.Select(m => m.EventType).Distinct().Count(),
            deliveries.Count,
            deliveries.Count(d => d.Status == OutboxDeliveryStatus.Processed),
            deliveries.Count(d => d.Status == OutboxDeliveryStatus.Failed)
        );
    }

    private static OutboxDelivery BuildDelivery(Seeded candidate, string handler, int index, int sequence)
    {
        var created = candidate.CreatedAt;
        if (handler == LegacyHandler)
            return new OutboxDelivery
            {
                HandlerName = handler,
                Status = OutboxDeliveryStatus.Failed,
                Attempts = 1,
                NextAttemptAt = created,
                LastError = string.Format(Messages.Event_HandlerNotRegistered, handler, candidate.EventType),
                CreatedAt = created,
            };

        var roll = SeedHash.Of(sequence, index, 61) % 100;
        var isEmail = handler.EndsWith("EmailHandler", StringComparison.Ordinal);

        if (isEmail && roll < 5)
            return new OutboxDelivery
            {
                HandlerName = handler,
                Status = OutboxDeliveryStatus.Failed,
                Attempts = MaxAttempts,
                NextAttemptAt = created.AddSeconds(RetryDelaysSeconds.Sum()),
                LastError = TimeoutError,
                CreatedAt = created,
            };

        if (roll >= 5 && roll < 13)
        {
            var retryAt = created.AddSeconds(RetryDelaysSeconds[0]);
            return new OutboxDelivery
            {
                HandlerName = handler,
                Status = OutboxDeliveryStatus.Processed,
                Attempts = 2,
                NextAttemptAt = retryAt,
                ProcessedAt = retryAt.AddSeconds(1 + SeedHash.Of(sequence, index, 62) % 20),
                CreatedAt = created,
            };
        }

        return new OutboxDelivery
        {
            HandlerName = handler,
            Status = OutboxDeliveryStatus.Processed,
            Attempts = 1,
            NextAttemptAt = created,
            ProcessedAt = created.AddSeconds(1 + SeedHash.Of(sequence, index, 63) % 45),
            CreatedAt = created,
        };
    }

    private static async Task<HashSet<(string EventType, int Key)>> LoadTakenKeysAsync(
        AppDbContext db,
        DateTime from,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OutboxMessages.AsNoTracking()
            .Where(m => m.CreatedAt >= from)
            .Select(m => new { m.EventType, m.Payload })
            .ToListAsync(cancellationToken);

        var taken = new HashSet<(string, int)>();
        foreach (var row in rows)
        {
            if (!KeyProperties.TryGetValue(row.EventType, out var property))
                continue;

            using var document = JsonDocument.Parse(row.Payload);
            if (
                document.RootElement.TryGetProperty(property, out var element)
                && element.TryGetInt32(out var key)
            )
                taken.Add((row.EventType, key));
        }

        return taken;
    }

    private static DateTime Created(DateTime occurredAt, DateTime now, int index, int salt)
    {
        var at = occurredAt.AddSeconds(1 + SeedHash.Of(index, salt, 64) % 3);
        var cap = now.AddSeconds(-30);
        return at > cap ? cap : at;
    }

    private static async Task<List<Seeded>> LoadCandidatesAsync(
        AppDbContext db,
        DateTime since,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var result = new List<Seeded>();

        var confirmed = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Charge
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.CompletedAt >= since
                && t.Order.Status == OrderStatus.Confirmed
            )
            .GroupBy(t => t.OrderId)
            .Select(g => new { OrderId = g.Key, At = g.Min(t => t.CompletedAt) })
            .OrderByDescending(x => x.At)
            .Take(60)
            .ToListAsync(cancellationToken);
        foreach (var row in confirmed)
        {
            var at = row.At!.Value;
            result.Add(
                new Seeded(
                    nameof(OrderConfirmed),
                    row.OrderId,
                    new OrderConfirmed(row.OrderId, at),
                    Created(at, now, row.OrderId, 1)
                )
            );
        }

        var cancelled = await db
            .Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.Cancelled && o.CancelledAt != null && o.CancelledAt >= since)
            .OrderByDescending(o => o.CancelledAt)
            .Select(o => new
            {
                o.OrderId,
                o.CancelReason,
                o.CancelledBy,
                o.CancelledAt,
            })
            .Take(30)
            .ToListAsync(cancellationToken);
        foreach (var row in cancelled)
        {
            var at = row.CancelledAt!.Value;
            result.Add(
                new Seeded(
                    nameof(OrderCancelled),
                    row.OrderId,
                    new OrderCancelled(row.OrderId, row.CancelReason, row.CancelledBy, at),
                    Created(at, now, row.OrderId, 2)
                )
            );
        }

        var refunds = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Refund
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.CompletedAt >= since
            )
            .OrderByDescending(t => t.CompletedAt)
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.OrderId,
                t.Amount,
                t.CompletedAt,
            })
            .Take(30)
            .ToListAsync(cancellationToken);
        foreach (var row in refunds)
        {
            var at = row.CompletedAt!.Value;
            result.Add(
                new Seeded(
                    nameof(OrderRefunded),
                    row.PaymentTransactionId,
                    new OrderRefunded(row.OrderId, row.PaymentTransactionId, row.Amount, at),
                    Created(at, now, row.PaymentTransactionId, 3)
                )
            );
        }

        var exchanges = await db
            .OrderExchanges.AsNoTracking()
            .Where(e => e.ExchangedAt >= since)
            .OrderByDescending(e => e.ExchangedAt)
            .Select(e => new
            {
                e.OrderId,
                ExchangeOrderId = e.NewOrderLine.OrderId,
                e.OldShowtimeId,
                e.NewShowtimeId,
                e.ExchangedAt,
            })
            .Take(15)
            .ToListAsync(cancellationToken);
        foreach (var row in exchanges)
            result.Add(
                new Seeded(
                    nameof(OrderExchanged),
                    row.ExchangeOrderId,
                    new OrderExchanged(
                        row.OrderId,
                        row.ExchangeOrderId,
                        row.OldShowtimeId,
                        row.NewShowtimeId,
                        row.ExchangedAt
                    ),
                    Created(row.ExchangedAt, now, row.ExchangeOrderId, 4)
                )
            );

        var closings = await db
            .DailyClosings.AsNoTracking()
            .Where(c => c.Status == DailyClosingStatus.Closed && c.ClosedAt != null && c.ClosedAt >= since)
            .Select(c => new
            {
                c.DailyClosingId,
                c.BusinessDate,
                c.ClosedAt,
            })
            .ToListAsync(cancellationToken);
        foreach (var row in closings)
        {
            var at = row.ClosedAt!.Value;
            result.Add(
                new Seeded(
                    nameof(DailyClosed),
                    row.DailyClosingId,
                    new DailyClosed(row.DailyClosingId, row.BusinessDate, at),
                    Created(at, now, row.DailyClosingId, 5)
                )
            );
        }

        var ended = await db
            .Showtimes.AsNoTracking()
            .Where(s =>
                s.Kind == ShowtimeKind.Regular
                && s.Status != ShowtimeStatus.Cancelled
                && s.EndTime >= since
                && s.EndTime <= now.AddMinutes(-10)
            )
            .OrderByDescending(s => s.EndTime)
            .Select(s => new { s.ShowtimeId, s.EndTime })
            .Take(40)
            .ToListAsync(cancellationToken);
        foreach (var row in ended)
            result.Add(
                new Seeded(
                    nameof(ShowtimeEnded),
                    row.ShowtimeId,
                    new ShowtimeEnded(row.ShowtimeId, row.EndTime),
                    Created(row.EndTime.AddMinutes(1 + SeedHash.Of(row.ShowtimeId, 1, 65) % 4), now, row.ShowtimeId, 6)
                )
            );

        var opened = await db
            .Showtimes.AsNoTracking()
            .Where(s => s.CreatedAt >= since && s.Status != ShowtimeStatus.Cancelled)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new
            {
                s.ShowtimeId,
                s.MovieId,
                s.CreatedAt,
            })
            .Take(25)
            .ToListAsync(cancellationToken);
        foreach (var row in opened)
            result.Add(
                new Seeded(
                    nameof(ShowtimeOpened),
                    row.ShowtimeId,
                    new ShowtimeOpened(row.ShowtimeId, row.MovieId, row.CreatedAt),
                    Created(row.CreatedAt, now, row.ShowtimeId, 7)
                )
            );

        var roomChanges = await db
            .ShowtimeRoomChanges.AsNoTracking()
            .Where(c => c.ChangedAt >= since)
            .Select(c => new
            {
                c.ShowtimeRoomChangeId,
                c.ShowtimeId,
                c.FromRoomId,
                c.ToRoomId,
                c.ChangedAt,
            })
            .ToListAsync(cancellationToken);
        foreach (var row in roomChanges)
            result.Add(
                new Seeded(
                    nameof(ShowtimeRoomChanged),
                    row.ShowtimeRoomChangeId,
                    new ShowtimeRoomChanged(
                        row.ShowtimeRoomChangeId,
                        row.ShowtimeId,
                        row.FromRoomId,
                        row.ToRoomId,
                        row.ChangedAt
                    ),
                    Created(row.ChangedAt, now, row.ShowtimeRoomChangeId, 8)
                )
            );

        var checkIns = await db
            .OrderLines.AsNoTracking()
            .Where(l => l.CheckedInAt != null && l.CheckedInAt >= since && l.ShowtimeId != null)
            .OrderByDescending(l => l.CheckedInAt)
            .Select(l => new
            {
                l.OrderId,
                l.OrderLineId,
                l.ShowtimeId,
                l.CheckedInAt,
            })
            .Take(60)
            .ToListAsync(cancellationToken);
        foreach (var row in checkIns)
        {
            var at = row.CheckedInAt!.Value;
            result.Add(
                new Seeded(
                    nameof(TicketCheckedIn),
                    row.OrderLineId,
                    new TicketCheckedIn(row.OrderId, row.OrderLineId, row.ShowtimeId!.Value, at),
                    Created(at, now, row.OrderLineId, 9)
                )
            );
        }

        var reviews = await db
            .Reviews.AsNoTracking()
            .Where(r => r.CreatedAt >= since)
            .Select(r => new
            {
                r.ReviewId,
                r.UserId,
                r.MovieId,
                r.CreatedAt,
            })
            .ToListAsync(cancellationToken);
        foreach (var row in reviews)
            result.Add(
                new Seeded(
                    nameof(ReviewChanged),
                    row.ReviewId,
                    new ReviewChanged(row.ReviewId, row.UserId, row.MovieId, row.CreatedAt),
                    Created(row.CreatedAt, now, row.ReviewId, 10)
                )
            );

        var giftCards = await db
            .GiftCards.AsNoTracking()
            .Where(g =>
                g.Type == GiftCardType.Gift && g.RecipientEmail != null && g.CreatedAt >= since
            )
            .Select(g => new { g.GiftCardId, g.CreatedAt })
            .ToListAsync(cancellationToken);
        foreach (var row in giftCards)
            result.Add(
                new Seeded(
                    nameof(GiftCardSent),
                    row.GiftCardId,
                    new GiftCardSent(row.GiftCardId, row.CreatedAt),
                    Created(row.CreatedAt, now, row.GiftCardId, 11)
                )
            );

        return result;
    }
}
