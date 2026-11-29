using Cinema.Application.Options;

namespace Cinema.Application.Utils;

public static class CodeGenerator
{
    private const string Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private static string _orderCodePrefix = BrandOptions.DefaultOrderCodePrefix;

    public static void Configure(string orderCodePrefix)
    {
        if (!string.IsNullOrWhiteSpace(orderCodePrefix))
            _orderCodePrefix = orderCodePrefix.Trim().ToUpperInvariant();
    }

    public static string GenerateOrderCode()
    {
        var suffix = new string(
            Enumerable.Range(0, 4).Select(_ => Chars[Random.Shared.Next(Chars.Length)]).ToArray()
        );

        return $"{_orderCodePrefix}{BusinessTime.Today():yyyyMMdd}{suffix}";
    }

    public static string GenerateTicketQrPayload(
        string orderCode,
        string seatRow,
        int seatNumber
    ) => $"{orderCode}-{seatRow}{seatNumber}";

    public static string GeneratePaymentTransactionId(string orderCode) =>
        $"{orderCode}{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

    public static string GenerateCounterTransactionCode(string orderCode) =>
        $"{orderCode}{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    public static string GenerateBankTransferTransactionCode(string orderCode) =>
        $"{orderCode}{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}T{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    public static string GenerateGiftCardTransactionCode(string orderCode) =>
        $"{orderCode}{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}G{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    public static string GenerateRefundTransactionCode(string chargeTransactionCode) =>
        $"{chargeTransactionCode}R{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}";
}
