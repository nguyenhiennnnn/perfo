using Cinema.Application.Services.Pricing;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class MarketingSeedGroup : ISeedGroup
{
    private const string ComboSolo = "Combo Solo";
    private const string ComboCouple = "Combo Couple";
    private const string ComboFamily = "Combo Gia Đình";
    private const string TicketAdult = "Người lớn";
    private const string TicketStudent = "Học sinh - sinh viên";
    private const string TicketChild = "Trẻ em";

    private sealed record HolidaySeed(string Name, int StartMonth, int StartDay, int EndMonth, int EndDay);

    private static readonly HolidaySeed[] Holidays =
    [
        new("Tết Dương lịch", 12, 31, 1, 2),
        new("Valentine", 2, 13, 2, 14),
        new("Quốc tế Phụ nữ 8/3", 3, 8, 3, 8),
        new("Lễ 30/4 - 1/5", 4, 29, 5, 2),
        new("Quốc tế Thiếu nhi 1/6", 6, 1, 6, 1),
        new("Quốc khánh 2/9", 9, 1, 9, 3),
        new("Halloween", 10, 31, 10, 31),
        new("Black Friday", 11, 25, 11, 28),
        new("Giáng sinh", 12, 23, 12, 26),
    ];

    public string Name => "marketing";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = DateTime.UtcNow;
        var today = BusinessTime.Today(now);

        var combos = (await db.Combos.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.First().ComboId);
        var ticketTypes = (await db.TicketTypes.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(t => t.Name)
            .ToDictionary(g => g.Key, g => g.First().TicketTypeId);
        var tiers = (await db.MembershipTiers.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(t => t.TierName)
            .ToDictionary(g => g.Key, g => g.First().TierId);
        var screenTypes = (await db.ScreenTypes.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(s => s.Name)
            .ToDictionary(g => g.Key, g => g.First().ScreenTypeId);
        var emails = new[] { SeedEmails.Customer1, SeedEmails.Customer2 };
        var assignees = (
            await db
                .Users.AsNoTracking()
                .Where(u => emails.Contains(u.Email))
                .Select(u => new { u.Email, u.UserId })
                .ToListAsync(cancellationToken)
        ).ToDictionary(u => u.Email, u => u.UserId);

        var specialDays = await SeedSpecialDaysAsync(db, now, today, cancellationToken);
        var rules = await SeedPricingRulesAsync(
            db,
            now,
            specialDays,
            screenTypes,
            cancellationToken
        );
        var promotions = await SeedPromotionsAsync(
            db,
            now,
            tiers,
            assignees,
            cancellationToken
        );
        var rewards = await SeedRewardsAsync(db, now, combos, cancellationToken);
        var challenges = await SeedChallengesAsync(db, now, today, cancellationToken);
        var plans = await SeedPlansAsync(db, now, cancellationToken);
        var bundles = await SeedBundlesAsync(db, now, combos, ticketTypes, cancellationToken);

        context.Logger.LogInformation(
            "Seeded marketing: {Days} special days, {Rules} pricing rules, {Promotions} promotions, {Rewards} rewards, {Challenges} challenges, {Plans} plans, {Bundles} bundles.",
            specialDays.Count,
            rules,
            promotions,
            rewards,
            challenges,
            plans,
            bundles
        );
    }

    private static async Task<Dictionary<string, int>> SeedSpecialDaysAsync(
        AppDbContext db,
        DateTime now,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        var existing = await db.SpecialDays.ToListAsync(cancellationToken);
        var known = existing.Select(d => (d.Name, d.StartDate)).ToHashSet();
        var created = new List<SpecialDay>();
        foreach (var year in new[] { today.Year - 1, today.Year, today.Year + 1 })
        foreach (var holiday in Holidays)
        {
            var startYear = holiday.StartMonth > holiday.EndMonth ? year - 1 : year;
            var start = new DateOnly(startYear, holiday.StartMonth, holiday.StartDay);
            var end = new DateOnly(year, holiday.EndMonth, holiday.EndDay);
            if (end < today.AddDays(-400) || start > today.AddDays(400))
                continue;

            if (!known.Add((holiday.Name, start)))
                continue;

            created.Add(
                new SpecialDay
                {
                    Name = holiday.Name,
                    StartDate = start,
                    EndDate = end,
                    IsActive = true,
                    CreatedAt = now.AddDays(-120),
                }
            );
        }

        if (created.Count > 0)
        {
            db.SpecialDays.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return existing
            .Concat(created)
            .Where(d => d.EndDate >= today.AddDays(-30))
            .GroupBy(d => d.Name)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.StartDate).First().SpecialDayId);
    }

    private static async Task<int> SeedPricingRulesAsync(
        AppDbContext db,
        DateTime now,
        Dictionary<string, int> specialDays,
        Dictionary<string, int> screenTypes,
        CancellationToken cancellationToken
    )
    {
        var existing = (await db.PricingRules.Select(r => r.Name).ToListAsync(cancellationToken))
            .ToHashSet();
        var rules = new List<PricingRule>
        {
            Rule(
                "Suất sáng giá ưu đãi",
                PricingRuleType.TimeOfDay,
                new PricingRuleCondition
                {
                    StartTime = new TimeOnly(8, 0),
                    EndTime = new TimeOnly(12, 0),
                },
                0.85m,
                10
            ),
            Rule(
                "Giờ vàng buổi tối",
                PricingRuleType.TimeOfDay,
                new PricingRuleCondition
                {
                    StartTime = new TimeOnly(18, 0),
                    EndTime = new TimeOnly(22, 0),
                },
                1.15m,
                20
            ),
            Rule(
                "Phụ thu cuối tuần",
                PricingRuleType.WeekDay,
                new PricingRuleCondition { DaysOfWeek = [0, 6] },
                1.1m,
                30
            ),
            Rule(
                "Thứ Ba vui vẻ",
                PricingRuleType.WeekDay,
                new PricingRuleCondition { DaysOfWeek = [2] },
                0.9m,
                40
            ),
            Rule(
                "Phụ thu ngày lễ",
                PricingRuleType.SpecialDay,
                new PricingRuleCondition { SpecialDayIds = [.. specialDays.Values] },
                1.2m,
                50
            ),
            Rule(
                "Phụ thu suất sắp kín chỗ",
                PricingRuleType.Occupancy,
                new PricingRuleCondition
                {
                    Tiers =
                    [
                        new OccupancyTier(70m, 90m, 48, 1.1m),
                        new OccupancyTier(90m, 100m, 24, 1.2m),
                    ],
                },
                null,
                60
            ),
        };

        if (screenTypes.TryGetValue("IMAX", out var imaxId))
        {
            var imax = Rule(
                "Phụ thu phòng IMAX",
                PricingRuleType.TimeOfDay,
                new PricingRuleCondition
                {
                    StartTime = new TimeOnly(0, 0),
                    EndTime = new TimeOnly(23, 59),
                },
                1.25m,
                70
            );
            imax.ScreenTypeIds = [imaxId];
            rules.Add(imax);
        }

        var created = rules.Where(r => !existing.Contains(r.Name)).ToList();
        foreach (var rule in created)
            rule.CreatedAt = now.AddDays(-100);

        if (created.Count > 0)
        {
            db.PricingRules.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static PricingRule Rule(
        string name,
        PricingRuleType type,
        PricingRuleCondition condition,
        decimal? value,
        int priority
    ) =>
        new()
        {
            Name = name,
            RuleType = type,
            ConditionJson = condition.ToJson(),
            AdjustmentMode = PricingAdjustmentMode.Multiplier,
            AdjustmentValue = value,
            Priority = priority,
            IsActive = true,
        };

    private static async Task<int> SeedPromotionsAsync(
        AppDbContext db,
        DateTime now,
        Dictionary<string, int> tiers,
        Dictionary<string, int> assignees,
        CancellationToken cancellationToken
    )
    {
        var existing = (
            await db.Promotions.IgnoreQueryFilters().Select(p => p.Code).ToListAsync(cancellationToken)
        ).ToHashSet();
        var goldIds = new[] { "Vàng", "Kim Cương" }
            .Where(tiers.ContainsKey)
            .Select(n => tiers[n])
            .ToList();

        var promotions = new List<Promotion>
        {
            Promo(
                "WELCOME10",
                "Chào bạn mới giảm 10%",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                10m,
                PromotionScope.WholeOrder,
                now.AddDays(-60),
                now.AddDays(120),
                p =>
                {
                    p.MaxDiscountAmount = 50_000m;
                    p.NewCustomersOnly = true;
                    p.PerCustomerLimit = 1;
                    p.TotalUsageLimit = 1_000;
                    p.Priority = 10;
                }
            ),
            Promo(
                "COMBO20",
                "Giảm 20% combo bắp nước",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                20m,
                PromotionScope.CombosOnly,
                now.AddDays(-30),
                now.AddDays(60),
                p =>
                {
                    p.MaxDiscountAmount = 40_000m;
                    p.PerCustomerLimit = 3;
                    p.Priority = 8;
                }
            ),
            Promo(
                "THUBA10",
                "Thứ Ba giảm 10% vé",
                PromotionType.AutoApply,
                PromotionDiscountType.Percent,
                10m,
                PromotionScope.TicketsOnly,
                null,
                null,
                p =>
                {
                    p.DaysOfWeek = [2];
                    p.MaxDiscountAmount = 30_000m;
                    p.Priority = 5;
                }
            ),
            Promo(
                "CUOITUAN50K",
                "Cuối tuần giảm 50.000đ",
                PromotionType.ManualCode,
                PromotionDiscountType.FixedAmount,
                50_000m,
                PromotionScope.WholeOrder,
                now.AddDays(-14),
                now.AddDays(45),
                p =>
                {
                    p.MinOrderAmount = 300_000m;
                    p.DaysOfWeek = [0, 5, 6];
                    p.BudgetAmount = 20_000_000m;
                    p.Priority = 7;
                }
            ),
            Promo(
                "QUAY15",
                "Quầy giảm 15% vé",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                15m,
                PromotionScope.TicketsOnly,
                now.AddDays(-20),
                now.AddDays(40),
                p =>
                {
                    p.Channel = SalesChannel.Counter;
                    p.MaxDiscountAmount = 30_000m;
                    p.Priority = 6;
                }
            ),
            Promo(
                "GOLD10",
                "Hội viên Vàng trở lên giảm 10%",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                10m,
                PromotionScope.WholeOrder,
                now.AddDays(-45),
                now.AddDays(90),
                p =>
                {
                    p.MembershipTierIds = goldIds;
                    p.MaxDiscountAmount = 80_000m;
                    p.IsExclusive = true;
                    p.Priority = 12;
                }
            ),
            Promo(
                "KHONGSUKIEN20K",
                "Giảm 20.000đ suất thường",
                PromotionType.ManualCode,
                PromotionDiscountType.FixedAmount,
                20_000m,
                PromotionScope.TicketsOnly,
                now.AddDays(-10),
                now.AddDays(50),
                p =>
                {
                    p.ExcludeEventShowtimes = true;
                    p.Priority = 3;
                }
            ),
            Promo(
                "TETSOM15",
                "Tết sớm giảm 15%",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                15m,
                PromotionScope.WholeOrder,
                now.AddDays(-120),
                now.AddDays(-30),
                p =>
                {
                    p.MaxDiscountAmount = 60_000m;
                    p.TotalUsageLimit = 300;
                }
            ),
            Promo(
                "HEVUI12",
                "Hè vui giảm 12%",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                12m,
                PromotionScope.WholeOrder,
                now.AddDays(10),
                now.AddDays(40),
                p => p.MaxDiscountAmount = 45_000m
            ),
            Promo(
                "CUGIAM5",
                "Ưu đãi cũ đã tạm dừng",
                PromotionType.ManualCode,
                PromotionDiscountType.Percent,
                5m,
                PromotionScope.WholeOrder,
                now.AddDays(-200),
                now.AddDays(-150),
                p => p.IsActive = false
            ),
        };

        foreach (var (email, code, name, discountType, value, max) in new[]
        {
            (SeedEmails.Customer1, "TRIAN30K", "Tri ân khách thân thiết", PromotionDiscountType.FixedAmount, 30_000m, (decimal?)null),
            (SeedEmails.Customer2, "SINHNHAT20", "Quà sinh nhật 20%", PromotionDiscountType.Percent, 20m, (decimal?)60_000m),
        })
        {
            if (!assignees.TryGetValue(email, out var userId))
                continue;

            promotions.Add(
                Promo(
                    code,
                    name,
                    PromotionType.PersonalCode,
                    discountType,
                    value,
                    PromotionScope.WholeOrder,
                    now.AddDays(-7),
                    now.AddDays(30),
                    p =>
                    {
                        p.AssignedUserId = userId;
                        p.PerCustomerLimit = 1;
                        p.MaxDiscountAmount = max;
                    }
                )
            );
        }

        var created = promotions.Where(p => !existing.Contains(p.Code)).ToList();
        if (created.Count > 0)
        {
            db.Promotions.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static Promotion Promo(
        string code,
        string name,
        PromotionType type,
        PromotionDiscountType discountType,
        decimal value,
        PromotionScope scope,
        DateTime? startsAt,
        DateTime? endsAt,
        Action<Promotion> configure
    )
    {
        var promotion = new Promotion
        {
            Code = code,
            Name = name,
            Type = type,
            DiscountType = discountType,
            DiscountValue = value,
            Scope = scope,
            StartsAt = startsAt,
            EndsAt = endsAt,
            IsActive = true,
            CreatedAt = (startsAt ?? DateTime.UtcNow.AddDays(-90)).AddDays(-7),
        };
        configure(promotion);
        return promotion;
    }

    private static async Task<int> SeedRewardsAsync(
        AppDbContext db,
        DateTime now,
        Dictionary<string, int> combos,
        CancellationToken cancellationToken
    )
    {
        var existing = (await db.LoyaltyRewards.Select(r => r.Name).ToListAsync(cancellationToken))
            .ToHashSet();
        var rewards = new List<LoyaltyReward>
        {
            Reward("Giảm 20% đơn hàng", LoyaltyRewardType.Discount, 600, 200, 30, r =>
            {
                r.DiscountType = PromotionDiscountType.Percent;
                r.DiscountValue = 20m;
                r.MaxDiscountAmount = 60_000m;
            }),
            Reward("Giảm 30.000đ", LoyaltyRewardType.Discount, 300, 300, 30, r =>
            {
                r.DiscountType = PromotionDiscountType.FixedAmount;
                r.DiscountValue = 30_000m;
            }),
            Reward("Voucher Tết sắp ra mắt", LoyaltyRewardType.Discount, 700, 120, 45, r =>
            {
                r.DiscountType = PromotionDiscountType.Percent;
                r.DiscountValue = 10m;
                r.ValidFrom = now.AddDays(20);
                r.ValidTo = now.AddDays(80);
            }),
            Reward("Quà mùa hè đã hết hàng", LoyaltyRewardType.Discount, 400, 0, 15, r =>
            {
                r.DiscountType = PromotionDiscountType.FixedAmount;
                r.DiscountValue = 25_000m;
                r.ValidFrom = now.AddDays(-90);
                r.ValidTo = now.AddDays(-10);
            }),
        };

        if (combos.TryGetValue(ComboSolo, out var soloId))
            rewards.Add(
                Reward("Combo Solo miễn phí", LoyaltyRewardType.FreeCombo, 800, 150, 30, r => r.ComboId = soloId)
            );

        if (combos.TryGetValue(ComboCouple, out var coupleId))
            rewards.Add(
                Reward("Combo Couple miễn phí", LoyaltyRewardType.FreeCombo, 1_200, 60, 30, r => r.ComboId = coupleId)
            );

        var created = rewards.Where(r => !existing.Contains(r.Name)).ToList();
        foreach (var reward in created)
            reward.CreatedAt = now.AddDays(-80);

        if (created.Count > 0)
        {
            db.LoyaltyRewards.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static LoyaltyReward Reward(
        string name,
        LoyaltyRewardType type,
        int pointsCost,
        int quantity,
        int validityDays,
        Action<LoyaltyReward> configure
    )
    {
        var reward = new LoyaltyReward
        {
            Name = name,
            Type = type,
            PointsCost = pointsCost,
            RemainingQuantity = quantity,
            CodeValidityDays = validityDays,
            IsActive = true,
        };
        configure(reward);
        return reward;
    }

    private static async Task<int> SeedChallengesAsync(
        AppDbContext db,
        DateTime now,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        var existing = (
            await db.LoyaltyChallenges.Select(c => c.Name).ToListAsync(cancellationToken)
        ).ToHashSet();
        var giftId = await db
            .LoyaltyRewards.Where(r => r.Name == "Combo Solo miễn phí")
            .Select(r => (int?)r.RewardId)
            .FirstOrDefaultAsync(cancellationToken);

        var challenges = new List<LoyaltyChallenge>
        {
            Challenge("Mê phim tháng này", "Xem 4 phim khác nhau trong tháng", today.AddDays(-20), today.AddDays(10), LoyaltyChallengeConditionType.DistinctMovies, 4, 300, null),
            Challenge("Marathon IMAX", "Xem 2 suất IMAX để nhận điểm thưởng", today.AddDays(7), today.AddDays(37), LoyaltyChallengeConditionType.Screenings, 2, 200, null),
            Challenge("Thử thách tháng trước", "Xem 3 phim khác nhau", today.AddDays(-60), today.AddDays(-31), LoyaltyChallengeConditionType.DistinctMovies, 3, 150, null),
        };

        if (giftId is { } gift)
            challenges.Add(
                Challenge("Ba suất cuối tuần", "Xem 3 suất vào cuối tuần để nhận combo", today.AddDays(-5), today.AddDays(25), LoyaltyChallengeConditionType.Screenings, 3, null, gift)
            );

        var created = challenges.Where(c => !existing.Contains(c.Name)).ToList();
        foreach (var challenge in created)
            challenge.CreatedAt = now.AddDays(-45);

        if (created.Count > 0)
        {
            db.LoyaltyChallenges.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static LoyaltyChallenge Challenge(
        string name,
        string description,
        DateOnly startsOn,
        DateOnly endsOn,
        LoyaltyChallengeConditionType condition,
        int target,
        int? rewardPoints,
        int? rewardGiftId
    ) =>
        new()
        {
            Name = name,
            Description = description,
            StartsOn = startsOn,
            EndsOn = endsOn,
            ConditionType = condition,
            TargetCount = target,
            RewardType =
                rewardGiftId is null ? LoyaltyChallengeRewardType.Points : LoyaltyChallengeRewardType.Gift,
            RewardPoints = rewardPoints,
            RewardGiftId = rewardGiftId,
            IsActive = true,
        };

    private static async Task<int> SeedPlansAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var existing = (
            await db.MembershipPlans.Select(p => p.Name).ToListAsync(cancellationToken)
        ).ToHashSet();
        var plans = new List<MembershipPlan>
        {
            Plan("Perfo Plus - Tháng", "Giảm giá vé và 1 vé miễn phí mỗi tháng", MembershipPlanPeriod.Monthly, 99_000m, 10m, 1, 60_000m, 10m, true, false),
            Plan("Perfo Plus - Quý", "Gói 3 tháng tiết kiệm hơn", MembershipPlanPeriod.Quarterly, 269_000m, 10m, 1, 60_000m, 10m, true, false),
            Plan("Perfo Max - Tháng", "Giảm sâu, 2 vé miễn phí mỗi tháng, cộng dồn khuyến mãi", MembershipPlanPeriod.Monthly, 199_000m, 15m, 2, 70_000m, 15m, true, true),
            Plan("Perfo Max - Quý", "Gói cao cấp 3 tháng", MembershipPlanPeriod.Quarterly, 549_000m, 15m, 2, 70_000m, 15m, true, true),
            Plan("Perfo Lite - Tháng (ngừng bán)", "Gói cũ đã ngừng bán", MembershipPlanPeriod.Monthly, 49_000m, 5m, 0, 0m, 5m, false, false),
        };

        var created = plans.Where(p => !existing.Contains(p.Name)).ToList();
        foreach (var plan in created)
        {
            plan.CreatedAt = now.AddDays(-75);
            if (plan.Name.Contains("ngừng bán"))
                plan.IsActive = false;
        }

        if (created.Count > 0)
        {
            db.MembershipPlans.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static MembershipPlan Plan(
        string name,
        string description,
        MembershipPlanPeriod period,
        decimal price,
        decimal ticketDiscount,
        int freeTickets,
        decimal conversionValue,
        decimal comboDiscount,
        bool earlyAccess,
        bool stackable
    ) =>
        new()
        {
            Name = name,
            Description = description,
            Period = period,
            Price = price,
            TicketDiscountPercent = ticketDiscount,
            FreeTicketsPerMonth = freeTickets,
            FreeTicketConversionValue = conversionValue,
            ComboDiscountPercent = comboDiscount,
            EarlyAccess = earlyAccess,
            StackableWithPromotions = stackable,
            IsActive = true,
        };

    private static async Task<int> SeedBundlesAsync(
        AppDbContext db,
        DateTime now,
        Dictionary<string, int> combos,
        Dictionary<string, int> ticketTypes,
        CancellationToken cancellationToken
    )
    {
        var existing = (
            await db.Bundles.IgnoreQueryFilters().Select(b => b.Name).ToListAsync(cancellationToken)
        ).ToHashSet();
        var bundles = new List<Bundle>();

        if (
            ticketTypes.TryGetValue(TicketAdult, out var adultId)
            && combos.TryGetValue(ComboCouple, out var coupleId)
        )
            bundles.Add(
                NewBundle(
                    "Vé đôi kèm combo",
                    "2 vé người lớn và 1 Combo Couple",
                    249_000m,
                    b =>
                    {
                        b.ValidFrom = now.AddDays(-30);
                        b.ValidTo = now.AddDays(90);
                        b.DailyLimit = 50;
                    },
                    (adultId, null, 2),
                    (null, coupleId, 1)
                )
            );

        if (
            ticketTypes.TryGetValue(TicketStudent, out var studentId)
            && combos.TryGetValue(ComboSolo, out var soloId)
        )
            bundles.Add(
                NewBundle(
                    "Học sinh sinh viên kèm combo",
                    "1 vé học sinh - sinh viên và 1 Combo Solo, suất ngày thường",
                    139_000m,
                    b =>
                    {
                        b.DaysOfWeek = [1, 2, 3, 4, 5];
                        b.AllowedFromTime = new TimeOnly(9, 0);
                        b.AllowedToTime = new TimeOnly(17, 0);
                    },
                    (studentId, null, 1),
                    (null, soloId, 1)
                )
            );

        if (
            ticketTypes.TryGetValue(TicketAdult, out var adult)
            && ticketTypes.TryGetValue(TicketChild, out var childId)
            && combos.TryGetValue(ComboFamily, out var familyId)
        )
            bundles.Add(
                NewBundle(
                    "Gia đình cuối tuần",
                    "2 vé người lớn, 2 vé trẻ em và 1 Combo Gia Đình",
                    429_000m,
                    b =>
                    {
                        b.DaysOfWeek = [0, 6];
                        b.ExcludesPromotions = true;
                        b.DailyLimit = 30;
                    },
                    (adult, null, 2),
                    (childId, null, 2),
                    (null, familyId, 1)
                )
            );

        var created = bundles.Where(b => !existing.Contains(b.Name)).ToList();
        foreach (var bundle in created)
            bundle.CreatedAt = now.AddDays(-35);

        if (created.Count > 0)
        {
            db.Bundles.AddRange(created);
            await db.SaveChangesAsync(cancellationToken);
        }

        return created.Count;
    }

    private static Bundle NewBundle(
        string name,
        string description,
        decimal price,
        Action<Bundle> configure,
        params (int? TicketTypeId, int? ComboId, int Quantity)[] items
    )
    {
        var bundle = new Bundle
        {
            Name = name,
            Description = description,
            Price = price,
            IsActive = true,
        };
        configure(bundle);
        foreach (var (ticketTypeId, comboId, quantity) in items)
            bundle.Items.Add(
                new BundleItem
                {
                    TicketTypeId = ticketTypeId,
                    ComboId = comboId,
                    Quantity = quantity,
                }
            );

        return bundle;
    }
}
