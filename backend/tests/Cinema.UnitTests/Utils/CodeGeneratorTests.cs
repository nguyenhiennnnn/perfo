using Cinema.Application.Utils;
using Shouldly;

namespace Cinema.UnitTests.Utils;

public class CodeGeneratorTests
{
    [Fact]
    public void GenerateOrderCode_StartsWithBKPrefixAndTodaysDate()
    {
        var code = CodeGenerator.GenerateOrderCode();

        code.ShouldStartWith("BK" + DateTime.UtcNow.ToString("yyyyMMdd"));
        code.Length.ShouldBe(2 + 8 + 4);
    }

    [Fact]
    public void GenerateOrderCode_SuffixOnlyContainsUppercaseLettersAndDigits()
    {
        var code = CodeGenerator.GenerateOrderCode();
        var suffix = code[^4..];

        suffix.ShouldAllBe(c => char.IsUpper(c) || char.IsDigit(c));
    }

    [Fact]
    public void GenerateOrderCode_IsHighlyUnlikelyToCollideAcrossManyCalls()
    {
        var codes = Enumerable
            .Range(0, 500)
            .Select(_ => CodeGenerator.GenerateOrderCode())
            .ToList();

        codes.Distinct().Count().ShouldBeGreaterThanOrEqualTo(codes.Count - 5);
    }

    [Theory]
    [InlineData("BK20260101ABCD", "A", 12, "BK20260101ABCD-A12")]
    [InlineData("BK20260101ABCD", "H", 1, "BK20260101ABCD-H1")]
    public void GenerateTicketQrPayload_ConcatenatesOrderCodeAndSeat(
        string orderCode,
        string seatRow,
        int seatNumber,
        string expected
    )
    {
        CodeGenerator.GenerateTicketQrPayload(orderCode, seatRow, seatNumber).ShouldBe(expected);
    }

    [Fact]
    public void GeneratePaymentTransactionId_StartsWithOrderCodeFollowedByUnixTimestamp()
    {
        const string orderCode = "BK20260101ABCD";

        var transactionId = CodeGenerator.GeneratePaymentTransactionId(orderCode);

        transactionId.ShouldStartWith(orderCode);
        var suffix = transactionId[orderCode.Length..];
        long.TryParse(suffix, out _)
            .ShouldBeTrue("the remainder must be a parseable unix timestamp");
    }
}
