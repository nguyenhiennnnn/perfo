using Cinema.Application.Caching;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;

namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal enum DiscountOutcome
{
    Confirmed,
    PartialRefund,
    Cancelled,
    Expired,
    Pending,
}

internal sealed record DiscountShowtime(
    SeedShowtime Seed,
    int MovieId,
    int? AgeRatingId,
    int? ScreenTypeId,
    ShowtimeKind Kind,
    DateOnly BusinessDate
);

internal sealed record DiscountPlan(
    SalesChannel Channel,
    DiscountShowtime Showtime,
    DateTime CreatedAt,
    DiscountOutcome Outcome,
    SeedBuyer? Buyer,
    SeedStaff? Employee,
    BundleSnapshot? Bundle,
    int BundleUnits,
    int SeatCount,
    Combo? Combo,
    int ComboQuantity,
    bool UseCode
);

internal static class OrderSeedDiscount
{
    public const string CodePrefix = "DEMOD";
    public const int PlanCount = 160;
    public const int RandomSeed = 20_260_202;
    public const int GatewaySequenceOffset = 10_000;

    public static string Code(int sequence) => $"{CodePrefix}{sequence:D5}";
}
