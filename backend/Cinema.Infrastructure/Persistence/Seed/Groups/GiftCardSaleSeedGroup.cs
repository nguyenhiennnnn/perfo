using Cinema.Application.Services.GiftCards;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class GiftCardSaleSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260405;
    private const long GatewayIdBase = 16_000_000;

    private enum Outcome
    {
        ScheduledSend,
        SentNow,
        SentScheduled,
        Expired,
        Cancelled,
        CancelledScheduled,
        UnpaidHold,
        UnpaidExpired,
    }

    private sealed record Line(
        decimal Amount,
        string RecipientName,
        string RecipientEmail,
        string? Message
    );

    private sealed record Spec(
        string Code,
        string BuyerEmail,
        Outcome Outcome,
        PaymentMethod Method,
        double AgeDays,
        Line[] Lines,
        double? SendOffsetDays = null,
        double? ExpiresOffsetDays = null
    );

    private static readonly Spec[] Specs =
    [
        new(
            "DEMOGIFT01",
            SeedEmails.Customer1,
            Outcome.ScheduledSend,
            PaymentMethod.VNPay,
            2,
            [new(500_000m, "Nguyễn Thu Trang", "thutrang@gift.cinema.local", "Chúc mừng sinh nhật, đi xem phim thật vui nhé!")],
            SendOffsetDays: 6
        ),
        new(
            "DEMOGIFT02",
            SeedEmails.Customer2,
            Outcome.ScheduledSend,
            PaymentMethod.Momo,
            1,
            [new(200_000m, "Lê Hoàng Nam", "hoangnam@gift.cinema.local", null)],
            SendOffsetDays: 20
        ),
        new(
            "DEMOGIFT03",
            SeedEmails.Customer3,
            Outcome.SentNow,
            PaymentMethod.Stripe,
            20,
            [new(300_000m, "Phạm Quỳnh Anh", "quynhanh@gift.cinema.local", "Quà cảm ơn vì đã giúp mình tuần vừa rồi.")]
        ),
        new(
            "DEMOGIFT04",
            SeedEmails.Customer1,
            Outcome.SentScheduled,
            PaymentMethod.VNPay,
            15,
            [new(1_000_000m, "Trần Gia Bảo", "giabao@gift.cinema.local", "Kỷ niệm một năm ngày cưới, chúc hai bạn hạnh phúc.")],
            SendOffsetDays: -10
        ),
        new(
            "DEMOGIFT05",
            SeedEmails.Customer4,
            Outcome.SentNow,
            PaymentMethod.Momo,
            5,
            [new(100_000m, "Đỗ Minh Châu", "minhchau@gift.cinema.local", null)]
        ),
        new(
            "DEMOGIFT06",
            SeedEmails.Customer2,
            Outcome.SentNow,
            PaymentMethod.VNPay,
            8,
            [new(2_000_000m, "Vũ Thanh Hằng", "thanhhang@gift.cinema.local", "Tặng cả nhà một buổi xem phim cuối tuần.")],
            ExpiresOffsetDays: 5
        ),
        new(
            "DEMOGIFT07",
            SeedEmails.Customer4,
            Outcome.SentNow,
            PaymentMethod.Stripe,
            6,
            [
                new(100_000m, "Hoàng Đức Minh", "ducminh@gift.cinema.local", "Thưởng nhân viên xuất sắc quý này."),
                new(200_000m, "Bùi Ngọc Lan", "ngoclan@gift.cinema.local", "Thưởng nhân viên xuất sắc quý này."),
                new(300_000m, "Ngô Thanh Sơn", "thanhson@gift.cinema.local", "Thưởng nhân viên xuất sắc quý này."),
            ]
        ),
        new(
            "DEMOGIFT08",
            SeedEmails.Customer3,
            Outcome.Expired,
            PaymentMethod.VNPay,
            70,
            [new(150_000m, "Lý Khánh Vy", "khanhvy@gift.cinema.local", null)],
            ExpiresOffsetDays: -10
        ),
        new(
            "DEMOGIFT09",
            SeedEmails.Customer1,
            Outcome.Expired,
            PaymentMethod.Momo,
            60,
            [new(50_000m, "Cao Tuấn Kiệt", "tuankiet@gift.cinema.local", "Quà tặng nhỏ cho bạn.")],
            ExpiresOffsetDays: -3
        ),
        new(
            "DEMOGIFT10",
            SeedEmails.Customer2,
            Outcome.Cancelled,
            PaymentMethod.VNPay,
            12,
            [new(500_000m, "Đặng Mai Phương", "maiphuong@gift.cinema.local", "Mừng tân gia.")]
        ),
        new(
            "DEMOGIFT11",
            SeedEmails.Customer4,
            Outcome.CancelledScheduled,
            PaymentMethod.Stripe,
            9,
            [new(250_000m, "Trương Quốc Huy", "quochuy@gift.cinema.local", null)],
            SendOffsetDays: 15
        ),
        new(
            "DEMOGIFT12",
            SeedEmails.Customer3,
            Outcome.UnpaidHold,
            PaymentMethod.VNPay,
            0,
            [new(400_000m, "Phan Bảo Ngọc", "baongoc@gift.cinema.local", null)]
        ),
        new(
            "DEMOGIFT13",
            SeedEmails.Customer1,
            Outcome.UnpaidExpired,
            PaymentMethod.Momo,
            2,
            [new(300_000m, "Hồ Thanh Tâm", "thanhtam@gift.cinema.local", "Chúc mừng tốt nghiệp.")]
        ),
    ];

    public string Name => "gift-card-sales";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        if (await db.GiftCards.AnyAsync(cancellationToken))
            return;

        var emails = Specs.Select(s => s.BuyerEmail).Distinct().ToList();
        var buyers = await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email))
            .Select(u => new
            {
                u.Email,
                u.UserId,
                u.FullName,
            })
            .ToDictionaryAsync(u => u.Email, cancellationToken);
        if (buyers.Count == 0)
            return;

        var settings = await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var holdMinutes = settings?.HoldDurationMinutes ?? CinemaSettings.DefaultHoldDurationMinutes;
        var validityMonths =
            settings?.GiftCardValidityMonths ?? CinemaSettings.DefaultGiftCardValidityMonths;

        var now = DateTime.UtcNow;
        var random = new Random(RandomSeed);
        var usedCodes = new HashSet<string>();
        var orders = new List<Order>();
        var cards = 0;
        var sequence = 0;

        foreach (var spec in Specs)
        {
            sequence++;
            if (!buyers.TryGetValue(spec.BuyerEmail, out var buyer))
                continue;

            var createdAt = now.AddDays(-spec.AgeDays);
            if (spec.Outcome == Outcome.UnpaidHold)
                createdAt = now.AddMinutes(-3);

            var order = new Order
            {
                OrderCode = spec.Code,
                Type = OrderType.GiftCard,
                Channel = SalesChannel.Online,
                UserId = buyer.UserId,
                CustomerName = buyer.FullName,
                Status = spec.Outcome switch
                {
                    Outcome.UnpaidHold => OrderStatus.Pending,
                    Outcome.UnpaidExpired => OrderStatus.Expired,
                    _ => OrderStatus.Confirmed,
                },
                CreatedAt = createdAt,
                ExpiresAt = createdAt.AddMinutes(holdMinutes),
            };

            var lines = new List<(OrderLine Line, Line Data)>();
            foreach (var data in spec.Lines)
            {
                var line = new OrderLine
                {
                    LineType = OrderLineType.GiftCard,
                    Description = string.Format(
                        Messages.Order_GiftCardLineDescription,
                        GiftCardRules.FormatMoney(data.Amount)
                    ),
                    Quantity = 1,
                    UnitListPrice = data.Amount,
                    LockedUnitPrice = data.Amount,
                    GiftRecipientEmail = data.RecipientEmail,
                    GiftRecipientName = data.RecipientName,
                    GiftMessage = data.Message,
                };
                order.Lines.Add(line);
                lines.Add((line, data));
            }

            OrderPricing.ApplyTotals(order);
            orders.Add(order);

            if (order.Status != OrderStatus.Confirmed)
            {
                foreach (var (line, _) in lines)
                {
                    line.GiftSendAt = spec.SendOffsetDays is { } offset ? now.AddDays(offset) : null;
                }

                continue;
            }

            var paidAt = createdAt.AddMinutes(3);
            order.PaymentTransactions.Add(
                new PaymentTransaction
                {
                    Type = PaymentTransactionType.Charge,
                    Method = spec.Method,
                    Amount = order.FinalAmount,
                    TransactionCode = $"{order.OrderCode}{new DateTimeOffset(DateTime.SpecifyKind(paidAt, DateTimeKind.Utc)).ToUnixTimeSeconds()}0",
                    GatewayTransactionId = (GatewayIdBase + sequence * 10).ToString(),
                    GatewayResponseCode = "00",
                    Status = PaymentStatus.Success,
                    CreatedAt = paidAt,
                    CompletedAt = paidAt.AddMinutes(1),
                }
            );

            foreach (var (line, data) in lines)
            {
                var card = BuildCard(
                    spec,
                    data,
                    buyer.UserId,
                    paidAt,
                    validityMonths,
                    now,
                    NextCode(random, usedCodes)
                );
                card.LedgerEntries.Add(
                    new GiftCardLedger
                    {
                        EntryType = GiftCardLedgerType.Issue,
                        BalanceChange = card.FaceValue,
                        ReservedChange = 0m,
                        BalanceAfter = card.FaceValue,
                        ReservedAfter = 0m,
                        Order = order,
                        OccurredAt = paidAt,
                    }
                );

                if (spec.Outcome is Outcome.Expired or Outcome.Cancelled or Outcome.CancelledScheduled)
                {
                    var closedAt =
                        spec.Outcome == Outcome.Expired
                            ? card.ExpiresAt
                            : paidAt.AddDays(2 + random.NextDouble() * 2);
                    card.LedgerEntries.Add(
                        new GiftCardLedger
                        {
                            EntryType =
                                spec.Outcome == Outcome.Expired
                                    ? GiftCardLedgerType.Expire
                                    : GiftCardLedgerType.Cancel,
                            BalanceChange = -card.FaceValue,
                            ReservedChange = 0m,
                            BalanceAfter = 0m,
                            ReservedAfter = 0m,
                            OccurredAt = closedAt,
                        }
                    );
                    card.Balance = 0m;
                }

                line.GiftCard = card;
                line.GiftSendAt = card.SendAt;
                cards++;
            }
        }

        if (orders.Count == 0)
            return;

        db.Orders.AddRange(orders);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Orders} gift card orders and {Cards} gift cards.",
            orders.Count,
            cards
        );
    }

    private static GiftCard BuildCard(
        Spec spec,
        Line data,
        int purchaserId,
        DateTime paidAt,
        int validityMonths,
        DateTime now,
        string code
    )
    {
        var sendAt = spec.SendOffsetDays is { } offset ? (DateTime?)now.AddDays(offset) : null;

        var expiresAt = spec.ExpiresOffsetDays is { } expiresOffset
            ? now.AddDays(expiresOffset)
            : paidAt.AddMonths(validityMonths);

        return new GiftCard
        {
            Code = code,
            Type = GiftCardType.Gift,
            FaceValue = data.Amount,
            Balance = data.Amount,
            ReservedAmount = 0m,
            PurchaserUserId = purchaserId,
            RecipientEmail = data.RecipientEmail,
            RecipientName = data.RecipientName,
            Message = data.Message,
            SendAt = sendAt,
            ExpiresAt = expiresAt,
            Status = spec.Outcome switch
            {
                Outcome.ScheduledSend => GiftCardStatus.PendingSend,
                Outcome.Expired => GiftCardStatus.Expired,
                Outcome.Cancelled or Outcome.CancelledScheduled => GiftCardStatus.Cancelled,
                _ => GiftCardStatus.Sent,
            },
            CreatedAt = paidAt,
        };
    }

    private static string NextCode(Random random, HashSet<string> used)
    {
        while (true)
        {
            var code = new string(
                Enumerable
                    .Range(0, FieldLengths.GiftCardCode)
                    .Select(_ => CodeAlphabets.Unambiguous[random.Next(CodeAlphabets.Unambiguous.Length)])
                    .ToArray()
            );
            if (used.Add(code))
                return code;
        }
    }
}
