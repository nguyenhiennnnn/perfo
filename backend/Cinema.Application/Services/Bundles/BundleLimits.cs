using Cinema.Shared.Constants;

namespace Cinema.Application.Services.Bundles;

public static class BundleLimits
{
    public const decimal MaxPrice = MoneyLimits.MaxAmount;
    public const int MaxItems = 20;
    public const int MaxItemQuantity = 50;
    public const int MaxDailyLimit = 100_000;
    public const int RetailCandidateShowtimes = 1000;
    public const int RetailSampleShowtimes = 30;
}
