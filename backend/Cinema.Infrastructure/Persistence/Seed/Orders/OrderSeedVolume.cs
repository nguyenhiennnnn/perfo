using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal static class OrderSeedVolume
{
    public const string CodePrefix = "DEMOV";
    public const int OrderCount = 360;
    public const int RandomSeed = 20_260_101;

    private static readonly string[] WalkInNames =
    [
        "Nguyễn Văn An",
        "Trần Thị Bích",
        "Lê Quốc Huy",
        "Phạm Minh Châu",
        "Hoàng Gia Bảo",
        "Vũ Ngọc Anh",
        "Đặng Thanh Tùng",
        "Bùi Thu Hà",
        "Đỗ Khánh Linh",
        "Ngô Đức Thắng",
    ];

    public static string Code(int sequence) => $"{CodePrefix}{sequence:D5}";

    public static T Pick<T>(Random random, params (T Value, int Weight)[] options)
    {
        var roll = random.Next(options.Sum(o => o.Weight));
        foreach (var (value, weight) in options)
        {
            if (roll < weight)
                return value;

            roll -= weight;
        }

        return options[^1].Value;
    }

    public static int ShowtimeWeight(DateTime startUtc, DateTime now)
    {
        var local = BusinessTime.ToLocal(startUtc);
        var dayWeight = local.DayOfWeek switch
        {
            DayOfWeek.Saturday or DayOfWeek.Sunday => 20,
            DayOfWeek.Friday => 13,
            _ => 10,
        };
        var hourWeight = local.Hour switch
        {
            >= 18 and <= 21 => 30,
            >= 11 and < 18 => 12,
            _ => 6,
        };
        var distance = Math.Abs(
            BusinessTime.LocalDate(startUtc).DayNumber - BusinessTime.LocalDate(now).DayNumber
        );
        return dayWeight * hourWeight * (distance <= 7 ? 2 : 1);
    }

    public static PaymentMethod PickGateway(Random random) =>
        Pick(random, (PaymentMethod.VNPay, 50), (PaymentMethod.Momo, 30), (PaymentMethod.Stripe, 20));

    public static PaymentMethod OtherGateway(PaymentMethod method) =>
        method == PaymentMethod.VNPay ? PaymentMethod.Momo : PaymentMethod.VNPay;

    public static (string Name, string? Phone) WalkInCustomer(Random random) =>
        (
            WalkInNames[random.Next(WalkInNames.Length)],
            $"09{random.Next(10_000_000, 99_999_999)}"
        );

    public static DateTime CreatedAt(
        Random random,
        SalesChannel channel,
        DateTime start,
        DateTime now,
        int holdMinutes
    )
    {
        var leadMinutes = channel == SalesChannel.Online
            ? random.Next(60, 3_600)
            : random.Next(5, 180);
        var latest = now.AddMinutes(-(holdMinutes + 6 + random.Next(0, 240)));
        var created = start.AddMinutes(-leadMinutes);
        return created < latest ? created : latest;
    }

    public static DateTime CancelledAt(
        Random random,
        DateTime paidAt,
        DateTime start,
        DateTime now
    )
    {
        var beforeStart = start.AddMinutes(-10);
        var beforeNow = now.AddMinutes(-1);
        var latest = beforeStart < beforeNow ? beforeStart : beforeNow;
        var earliest = paidAt.AddMinutes(2);
        if (latest <= earliest)
            return earliest;

        return earliest.AddMinutes(random.Next(0, (int)(latest - earliest).TotalMinutes + 1));
    }

    public static decimal GatewayFee(PaymentMethod method, decimal amount) =>
        method switch
        {
            PaymentMethod.VNPay => OrderPricing.RoundToDong(amount * 0.011m),
            PaymentMethod.Momo => OrderPricing.RoundToDong(amount * 0.015m),
            PaymentMethod.Stripe => OrderPricing.RoundToDong(amount * 0.029m) + 1_000m,
            _ => 0m,
        };

    public static PaymentTransaction AddGatewayCharge(
        Order order,
        PaymentMethod method,
        decimal amount,
        DateTime at,
        int sequence,
        int index,
        int? performedByUserId,
        bool success
    )
    {
        var charge = new PaymentTransaction
        {
            Type = PaymentTransactionType.Charge,
            Method = method,
            Amount = amount,
            GatewayFee = success ? GatewayFee(method, amount) : 0m,
            TransactionCode = TransactionCode(order.OrderCode, at, index),
            GatewayTransactionId = success ? GatewayTransactionId(method, sequence, index) : null,
            GatewayResponseCode = success ? SuccessCode(method) : FailureCode(method),
            Status = success ? PaymentStatus.Success : PaymentStatus.Failed,
            CreatedAt = at,
            CompletedAt = success ? at.AddMinutes(1) : null,
            PerformedByUserId = performedByUserId,
        };
        order.PaymentTransactions.Add(charge);
        return charge;
    }

    private static string GatewayTransactionId(PaymentMethod method, int sequence, int index) =>
        method switch
        {
            PaymentMethod.Stripe => $"pi_seed{sequence:D5}{index}",
            PaymentMethod.Momo => (36_000_000L + sequence * 10L + index).ToString(),
            _ => (24_000_000L + sequence * 10L + index).ToString(),
        };

    private static string SuccessCode(PaymentMethod method) =>
        method switch
        {
            PaymentMethod.Stripe => "succeeded",
            PaymentMethod.Momo => "0",
            _ => OrderSeedKit.VnPaySuccessCode,
        };

    private static string FailureCode(PaymentMethod method) =>
        method switch
        {
            PaymentMethod.Stripe => "card_declined",
            PaymentMethod.Momo => "1006",
            _ => "24",
        };

    private static string TransactionCode(string orderCode, DateTime at, int index)
    {
        var utc = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return $"{orderCode}{new DateTimeOffset(utc).ToUnixTimeSeconds()}{index}";
    }
}
