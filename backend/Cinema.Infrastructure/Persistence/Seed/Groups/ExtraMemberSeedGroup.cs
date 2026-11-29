using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ExtraMemberSeedGroup : ISeedGroup
{
    private const string CustomerPassword = "Customer@123";
    private const string EmployeePassword = "Employee@123";

    private sealed record LotSeed(
        LoyaltyLotType Type,
        int Points,
        int DaysAgo,
        int Redeemed,
        int AdjustedDown,
        int Revoked
    );

    private sealed record CustomerSeed(
        UserSeed User,
        int JoinedDaysAgo,
        LotSeed[] Lots,
        bool MarketingOptIn,
        bool Personalized,
        bool Reminder
    );

    private sealed record EmployeeSeed(UserSeed User, int PositionId, int HiredMonthsAgo);

    private sealed record ReferralSeed(string ReferrerEmail, string ReferredEmail, bool Granted);

    private sealed record Ledger(
        LoyaltyPointEntry Entry,
        List<LoyaltyPointTransaction> Transactions,
        int Debt
    );

    private static readonly CustomerSeed[] Customers =
    [
        Customer(
            5,
            "Nguyễn Thị Mai Phương",
            "0864152677",
            Gender.Female,
            new(1994, 2, 11),
            40,
            [],
            verified: false
        ),
        Customer(
            6,
            "Trần Văn Hiếu",
            "0376645554",
            Gender.Male,
            new(1991, 9, 23),
            90,
            [Earn(120, 60), Earn(80, 20)],
            marketing: true
        ),
        Customer(
            7,
            "Lê Thị Ngọc Ánh",
            "0332209255",
            Gender.Female,
            new(2000, 12, 5),
            10,
            []
        ),
        Customer(
            8,
            "Phạm Đức Thịnh",
            "0582329010",
            Gender.Male,
            new(1987, 4, 17),
            230,
            [Earn(350, 200, redeemed: 300), Earn(280, 45)],
            marketing: true
        ),
        Customer(
            9,
            "Hoàng Thị Kim Chi",
            "0817650681",
            Gender.Female,
            new(1992, 6, 30),
            200,
            [Earn(400, 150), Earn(250, 90)],
            active: false
        ),
        Customer(
            10,
            "Vũ Minh Quân",
            "0359521132",
            Gender.Male,
            new(1996, 10, 8),
            330,
            [Earn(900, 300, redeemed: 600), Earn(700, 120), Earn(650, 30), Bonus(300, 25)],
            marketing: true
        ),
        Customer(
            11,
            "Đặng Thị Thanh Tâm",
            "0387567366",
            Gender.Female,
            new(1989, 1, 19),
            130,
            [Earn(450, 100), Bonus(50, 10)]
        ),
        Customer(
            12,
            "Bùi Quang Huy",
            "0869247701",
            Gender.Male,
            new(1999, 3, 3),
            110,
            [Earn(520, 80)]
        ),
        Customer(
            13,
            "Đỗ Thị Hồng Nhung",
            "0585945354",
            Gender.Female,
            new(1985, 11, 27),
            360,
            [Earn(2200, 330, redeemed: 800), Earn(1800, 180), Earn(1500, 60), Adjustment(100, 40)],
            marketing: true
        ),
        Customer(
            14,
            "Ngô Văn Long",
            "0810547444",
            Gender.Male,
            new(1998, 8, 14),
            25,
            [],
            verified: false
        ),
        Customer(
            15,
            "Dương Thị Bảo Ngọc",
            "0322468337",
            Gender.Other,
            new(2002, 5, 9),
            60,
            [Earn(60, 15)],
            reminder: false
        ),
        Customer(
            16,
            "Lý Hoàng Phúc",
            "0390452046",
            Gender.Male,
            new(1993, 7, 21),
            280,
            [Earn(1200, 250, redeemed: 800), Earn(900, 70)]
        ),
        Customer(
            17,
            "Trịnh Thị Diễm My",
            "0564271108",
            Gender.Female,
            new(1995, 12, 12),
            170,
            [Earn(700, 140, adjustedDown: 50)],
            marketing: true
        ),
        Customer(
            18,
            "Mai Văn Tùng",
            "0964646889",
            Gender.Male,
            new(1983, 2, 25),
            230,
            [Earn(1500, 200), Earn(800, 50)],
            active: false
        ),
        Customer(
            19,
            "Phan Thị Quỳnh Như",
            "0568595177",
            Gender.Female,
            new(1997, 9, 2),
            420,
            [Earn(150, 400)],
            personalized: false
        ),
        Customer(
            20,
            "Võ Thanh Sơn",
            "0843203829",
            Gender.Male,
            new(1990, 1, 15),
            380,
            [Earn(3000, 355), Earn(2400, 100), Earn(600, 12)],
            marketing: true
        ),
        Customer(
            21,
            "Cao Thị Bích Hạnh",
            "0978244629",
            Gender.Female,
            new(1994, 4, 28),
            60,
            [Earn(500, 33)]
        ),
        Customer(
            22,
            "Tạ Quốc Việt",
            "0394310913",
            Gender.Male,
            new(1986, 6, 6),
            250,
            [Earn(1200, 220), Earn(800, 40)]
        ),
        Customer(
            23,
            "Hà Thị Thu Trang",
            "0386601993",
            Gender.Female,
            new(2003, 3, 21),
            15,
            [],
            verified: false
        ),
        Customer(
            24,
            "Lâm Minh Khang",
            "0365210512",
            Gender.Male,
            new(2004, 11, 11),
            50,
            [Earn(300, 20, redeemed: 300)]
        ),
        Customer(
            25,
            "Đinh Thị Yến Nhi",
            "0903323782",
            Gender.Female,
            new(1991, 8, 8),
            180,
            [Earn(4000, 150), Earn(1000, 20), Bonus(100, 5)],
            marketing: true
        ),
        Customer(
            26,
            "Châu Văn Đạt",
            "0784171561",
            Gender.Male,
            new(1988, 12, 30),
            335,
            [Earn(1100, 310), Earn(600, 90, revoked: 100)]
        ),
        Customer(
            27,
            "Hồ Thị Cẩm Tú",
            "0382871473",
            Gender.Female,
            new(1996, 2, 2),
            160,
            [Earn(220, 130)],
            active: false,
            personalized: false
        ),
        Customer(
            28,
            "Nguyễn Hữu Nghĩa",
            "0961148220",
            Gender.Male,
            new(1980, 5, 18),
            300,
            [Earn(2600, 280, redeemed: 1200), Earn(300, 14)]
        ),
        Customer(
            29,
            "Trần Thị Phương Thảo",
            "0899250632",
            Gender.Female,
            new(1993, 10, 19),
            230,
            [Earn(5200, 200, redeemed: 1200), Adjustment(50, 3)],
            marketing: true
        ),
        Customer(
            30,
            "Lê Anh Tuấn",
            "0768535617",
            Gender.Male,
            new(2001, 7, 7),
            70,
            [Earn(480, 55)]
        ),
        Customer(
            31,
            "Phạm Thị Hải Yến",
            "0343168813",
            Gender.Female,
            new(1999, 9, 9),
            8,
            [],
            verified: false
        ),
        Customer(
            32,
            "Vương Gia Bảo",
            "0778463837",
            Gender.Other,
            new(2005, 1, 26),
            5,
            [],
            reminder: false
        ),
        Customer(
            33,
            "Đoàn Thị Lệ Quyên",
            "0984662069",
            Gender.Female,
            new(1984, 3, 13),
            100,
            [Earn(900, 60)]
        ),
        Customer(
            34,
            "Kiều Văn Thành",
            "0584642988",
            Gender.Male,
            new(1992, 12, 24),
            340,
            [Earn(3100, 320, redeemed: 700), Earn(200, 9)]
        ),
        Customer(
            35,
            "Thái Thị Mỹ Duyên",
            "0845418366",
            Gender.Female,
            new(1995, 5, 30),
            430,
            [Earn(750, 170), Earn(100, 400)],
            personalized: false
        ),
        Customer(
            36,
            "Lương Văn Hậu",
            "0977169896",
            Gender.Male,
            new(1990, 9, 15),
            130,
            [Earn(600, 100, redeemed: 300, revoked: 450)],
            active: false
        ),
        Customer(
            37,
            "Quách Thị Thanh Vân",
            "0905043040",
            Gender.Female,
            new(1987, 7, 4),
            320,
            [Earn(7500, 300, redeemed: 1200), Earn(2500, 110), Earn(1000, 10)],
            marketing: true
        ),
        Customer(
            38,
            "Mai Thị Tuyết Nhung",
            "0852927214",
            Gender.Female,
            new(2000, 4, 1),
            3,
            [],
            verified: false
        ),
        Customer(
            39,
            "Huỳnh Văn Lợi",
            "0596851368",
            Gender.Male,
            new(1982, 10, 2),
            120,
            [Earn(640, 100)]
        ),
        Customer(
            40,
            "Âu Thị Thu Hiền",
            "0896489069",
            Gender.Female,
            new(1998, 6, 16),
            100,
            [Bonus(300, 20), Earn(2050, 90)],
            marketing: true
        ),
    ];

    private static readonly EmployeeSeed[] Employees =
    [
        StaffMember(
            "employee2",
            "Phan Thị Mỹ Linh",
            "0968833963",
            Gender.Female,
            new(1997, 3, 15),
            SeedUsers.PositionTicketSellerId,
            8
        ),
        StaffMember(
            "employee3",
            "Trương Quang Vinh",
            "0761356250",
            Gender.Male,
            new(1995, 11, 2),
            SeedUsers.PositionTicketSellerId,
            5
        ),
        StaffMember(
            "shiftlead2",
            "Cao Thị Bích Ngọc",
            "0791292558",
            Gender.Female,
            new(1991, 7, 29),
            SeedUsers.PositionShiftLeadId,
            10
        ),
        StaffMember(
            "employee.inactive2",
            "Đào Văn Khải",
            "0768335914",
            Gender.Male,
            new(1996, 2, 18),
            SeedUsers.PositionTicketSellerId,
            12,
            active: false
        ),
    ];

    private static readonly ReferralSeed[] Referrals =
    [
        new(SeedEmails.Customer1, SeedEmails.Customer3, true),
        new(SeedEmails.Customer3, SeedEmails.Customer4, true),
        new(SeedEmails.Customer2, Email(8), true),
        new(Email(10), Email(12), true),
        new(Email(13), Email(21), true),
        new(Email(20), Email(26), true),
        new(Email(29), Email(33), true),
        new(SeedEmails.Customer1, Email(7), false),
        new(SeedEmails.Customer2, Email(32), false),
        new(Email(10), Email(5), false),
        new(Email(13), Email(14), false),
        new(Email(20), Email(23), false),
        new(Email(25), Email(31), false),
        new(Email(29), Email(38), false),
    ];

    public string Name => "extra-members";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = DateTime.UtcNow;
        var settings =
            await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
            ?? new CinemaSettings();

        await SeedEmployeesAsync(context, now, cancellationToken);
        await SeedCustomersAsync(context, settings, now, cancellationToken);
        await BackfillTransactionsAsync(db, now, cancellationToken);
        await SeedReferralsAsync(db, settings, now, cancellationToken);
    }

    private static async Task SeedEmployeesAsync(
        SeedContext context,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var db = context.Db;
        var today = BusinessTime.Today(now);

        foreach (var seed in Employees)
        {
            var hireDate = today.AddMonths(-seed.HiredMonthsAgo);
            var user = await SeedUsers.FindAsync(db, seed.User.Email, cancellationToken);
            if (user is null)
            {
                user = SeedUsers.Build(seed.User, SeedUsers.EmployeeRoleId, context.Logger);
                user.CreatedAt = BusinessTime.StartOfDayUtc(hireDate);
                db.Users.Add(user);
            }
            else if (await db.Employees.AnyAsync(e => e.UserId == user.UserId, cancellationToken))
            {
                continue;
            }

            db.Employees.Add(
                new Employee
                {
                    User = user,
                    PositionId = seed.PositionId,
                    HireDate = hireDate,
                    IsActive = seed.User.IsActive,
                }
            );
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task SeedCustomersAsync(
        SeedContext context,
        CinemaSettings settings,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var db = context.Db;
        var cutoff = LoyaltyWindow.Cutoff(now, settings.LoyaltyWindowMonths);
        var tiers = await db
            .MembershipTiers.AsNoTracking()
            .OrderByDescending(t => t.MinPoints)
            .ToListAsync(cancellationToken);
        var adminId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var usedCodes = (
            await db
                .CustomerProfiles.AsNoTracking()
                .Where(p => p.ReferralCode != null)
                .Select(p => p.ReferralCode!)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        foreach (var seed in Customers)
        {
            var user = await SeedUsers.FindAsync(db, seed.User.Email, cancellationToken);
            if (user is null)
            {
                var oldestLot = seed.Lots.Select(l => l.DaysAgo).DefaultIfEmpty().Max();
                user = SeedUsers.Build(seed.User, SeedUsers.CustomerRoleId, context.Logger);
                user.CreatedAt = now.AddDays(-Math.Max(seed.JoinedDaysAgo, oldestLot + 3));
                db.Users.Add(user);
            }
            else if (
                await db.CustomerProfiles.AnyAsync(p => p.UserId == user.UserId, cancellationToken)
            )
            {
                continue;
            }

            var ledgers = seed
                .Lots.Select(l => BuildLedger(user, l, adminId, settings, now))
                .ToList();
            var earnLots = ledgers
                .Select(l => l.Entry)
                .Where(e => e.Type == LoyaltyLotType.Earn)
                .ToList();
            var rankPoints = earnLots
                .Where(e => e.EarnedAt > cutoff)
                .Sum(e => e.Points - e.RevokedPoints);
            var totalSpent = decimal.Round(
                earnLots.Sum(e => e.Points - e.RevokedPoints) * settings.PointsPerAmount,
                0
            );
            var tier = tiers.FirstOrDefault(t => t.MinPoints <= rankPoints);

            string code;
            do
            {
                code = ReferralCodeGenerator.Generate();
            } while (!usedCodes.Add(code));

            db.LoyaltyPointEntries.AddRange(ledgers.Select(l => l.Entry));
            db.LoyaltyPointTransactions.AddRange(ledgers.SelectMany(l => l.Transactions));
            db.CustomerProfiles.Add(
                new CustomerProfile
                {
                    User = user,
                    TierId = tier?.TierId,
                    Points = rankPoints,
                    PointDebt = ledgers.Sum(l => l.Debt),
                    TotalSpent = totalSpent,
                    MarketingOptIn = seed.MarketingOptIn,
                    PersonalizedRecommendations = seed.Personalized,
                    ReminderAndReviewInvites = seed.Reminder,
                    ReferralCode = code,
                }
            );
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }

    private static Ledger BuildLedger(
        User user,
        LotSeed lot,
        int? adminId,
        CinemaSettings settings,
        DateTime now
    )
    {
        var earnedAt = now.AddDays(-lot.DaysAgo);
        var expiresAt = earnedAt.AddMonths(settings.PointsExpiryMonths);
        var available = lot.Points - lot.Redeemed - lot.AdjustedDown;
        var taken = Math.Min(available, lot.Revoked);
        var expired = expiresAt <= now ? available - taken : 0;
        var remaining = available - taken - expired;
        var reminderDue =
            remaining > 0
            && expiresAt > now
            && expiresAt <= now.AddDays(settings.PointsExpiryReminderDays);

        var entry = new LoyaltyPointEntry
        {
            User = user,
            Type = lot.Type,
            Points = lot.Points,
            RevokedPoints = lot.Revoked,
            RemainingPoints = remaining,
            EarnedAt = earnedAt,
            ExpiresAt = expiresAt,
            ExpiryReminderSentAt = reminderDue ? now.AddDays(-1) : null,
        };

        var end = expiresAt < now ? expiresAt : now;
        var middle = earnedAt + (end - earnedAt) / 2;
        var transactions = new List<LoyaltyPointTransaction>
        {
            Transaction(
                user,
                entry,
                ToTransactionType(lot.Type),
                lot.Points,
                earnedAt,
                lot.Type == LoyaltyLotType.Adjustment ? adminId : null
            ),
        };
        if (lot.Redeemed > 0)
            transactions.Add(
                Transaction(user, entry, LoyaltyTransactionType.Redeem, -lot.Redeemed, middle, null)
            );
        if (lot.AdjustedDown > 0)
            transactions.Add(
                Transaction(
                    user,
                    entry,
                    LoyaltyTransactionType.Adjustment,
                    -lot.AdjustedDown,
                    middle,
                    adminId
                )
            );
        if (lot.Revoked > 0)
            transactions.Add(
                Transaction(
                    user,
                    entry,
                    LoyaltyTransactionType.Revoke,
                    -lot.Revoked,
                    earnedAt + (end - earnedAt) * 0.75,
                    null
                )
            );
        if (expired > 0)
            transactions.Add(
                Transaction(user, entry, LoyaltyTransactionType.Expire, -expired, expiresAt, null)
            );

        return new Ledger(entry, transactions, lot.Revoked - taken);
    }

    private static async Task BackfillTransactionsAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var entries = await db
            .LoyaltyPointEntries.AsNoTracking()
            .Where(e =>
                e.Points > 0 && !db.LoyaltyPointTransactions.Any(t => t.EntryId == e.EntryId)
            )
            .ToListAsync(cancellationToken);
        if (entries.Count == 0)
            return;

        foreach (var entry in entries)
        {
            db.LoyaltyPointTransactions.Add(
                new LoyaltyPointTransaction
                {
                    UserId = entry.UserId,
                    EntryId = entry.EntryId,
                    OrderId = entry.OrderId,
                    Type = ToTransactionType(entry.Type),
                    Points = entry.Points,
                    CreatedAt = entry.EarnedAt,
                }
            );
            if (entry.RevokedPoints > 0)
                db.LoyaltyPointTransactions.Add(
                    new LoyaltyPointTransaction
                    {
                        UserId = entry.UserId,
                        EntryId = entry.EntryId,
                        OrderId = entry.OrderId,
                        Type = LoyaltyTransactionType.Revoke,
                        Points = -entry.RevokedPoints,
                        CreatedAt = now,
                    }
                );
        }

        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    private static async Task SeedReferralsAsync(
        AppDbContext db,
        CinemaSettings settings,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        foreach (var seed in Referrals)
        {
            var referrer = await db
                .Users.AsNoTracking()
                .Where(u =>
                    u.Email == seed.ReferrerEmail
                    && u.IsActive
                    && u.CustomerProfile != null
                    && u.CustomerProfile.ReferralCode != null
                )
                .Select(u => new { u.UserId, u.CreatedAt })
                .FirstOrDefaultAsync(cancellationToken);
            var referred = await db
                .Users.AsNoTracking()
                .Where(u => u.Email == seed.ReferredEmail && u.CustomerProfile != null)
                .Select(u => new { u.UserId, u.CreatedAt })
                .FirstOrDefaultAsync(cancellationToken);
            if (referrer is null || referred is null)
                continue;

            if (
                await db.ReferralRelations.AnyAsync(
                    r => r.ReferredUserId == referred.UserId,
                    cancellationToken
                )
            )
                continue;

            var relation = new ReferralRelation
            {
                ReferrerUserId = referrer.UserId,
                ReferredUserId = referred.UserId,
                CreatedAt = referred.CreatedAt,
            };

            if (seed.Granted)
            {
                var firstEarnedAt = await db
                    .LoyaltyPointEntries.Where(e =>
                        e.UserId == referred.UserId && e.Type == LoyaltyLotType.Earn
                    )
                    .Select(e => (DateTime?)e.EarnedAt)
                    .MinAsync(cancellationToken);
                var grantedAt = new[]
                {
                    firstEarnedAt ?? referred.CreatedAt,
                    referred.CreatedAt,
                    referrer.CreatedAt,
                }.Max();
                if (grantedAt > now)
                    grantedAt = now;

                relation.RewardGrantedAt = grantedAt;
                AddBonusLot(
                    db,
                    referrer.UserId,
                    settings.ReferralReferrerPoints,
                    grantedAt,
                    settings.PointsExpiryMonths
                );
                AddBonusLot(
                    db,
                    referred.UserId,
                    settings.ReferralReferredPoints,
                    grantedAt,
                    settings.PointsExpiryMonths
                );
            }

            db.ReferralRelations.Add(relation);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }

    private static void AddBonusLot(
        AppDbContext db,
        int userId,
        int points,
        DateTime at,
        int expiryMonths
    )
    {
        if (points <= 0)
            return;

        var entry = new LoyaltyPointEntry
        {
            UserId = userId,
            Type = LoyaltyLotType.Bonus,
            Points = points,
            RemainingPoints = points,
            EarnedAt = at,
            ExpiresAt = at.AddMonths(expiryMonths),
        };
        db.LoyaltyPointEntries.Add(entry);
        db.LoyaltyPointTransactions.Add(
            new LoyaltyPointTransaction
            {
                UserId = userId,
                Entry = entry,
                Type = LoyaltyTransactionType.Bonus,
                Points = points,
                CreatedAt = at,
            }
        );
    }

    private static LoyaltyPointTransaction Transaction(
        User user,
        LoyaltyPointEntry entry,
        LoyaltyTransactionType type,
        int points,
        DateTime at,
        int? actorUserId
    ) =>
        new()
        {
            User = user,
            Entry = entry,
            Type = type,
            Points = points,
            ActorUserId = actorUserId,
            CreatedAt = at,
        };

    private static LoyaltyTransactionType ToTransactionType(LoyaltyLotType type) =>
        type switch
        {
            LoyaltyLotType.Earn => LoyaltyTransactionType.Earn,
            LoyaltyLotType.Bonus => LoyaltyTransactionType.Bonus,
            _ => LoyaltyTransactionType.Adjustment,
        };

    private static string Email(int number) => $"customer{number}@cinema.local";

    private static CustomerSeed Customer(
        int number,
        string fullName,
        string phone,
        Gender gender,
        DateOnly dateOfBirth,
        int joinedDaysAgo,
        LotSeed[] lots,
        bool active = true,
        bool verified = true,
        bool marketing = false,
        bool personalized = true,
        bool reminder = true
    ) =>
        new(
            new UserSeed(
                Email(number),
                CustomerPassword,
                fullName,
                phone,
                gender,
                dateOfBirth,
                active,
                verified
            ),
            joinedDaysAgo,
            lots,
            marketing,
            personalized,
            reminder
        );

    private static EmployeeSeed StaffMember(
        string localPart,
        string fullName,
        string phone,
        Gender gender,
        DateOnly dateOfBirth,
        int positionId,
        int hiredMonthsAgo,
        bool active = true
    ) =>
        new(
            new UserSeed(
                $"{localPart}@cinema.local",
                EmployeePassword,
                fullName,
                phone,
                gender,
                dateOfBirth,
                active
            ),
            positionId,
            hiredMonthsAgo
        );

    private static LotSeed Earn(
        int points,
        int daysAgo,
        int redeemed = 0,
        int adjustedDown = 0,
        int revoked = 0
    ) => new(LoyaltyLotType.Earn, points, daysAgo, redeemed, adjustedDown, revoked);

    private static LotSeed Bonus(int points, int daysAgo) =>
        new(LoyaltyLotType.Bonus, points, daysAgo, 0, 0, 0);

    private static LotSeed Adjustment(int points, int daysAgo) =>
        new(LoyaltyLotType.Adjustment, points, daysAgo, 0, 0, 0);
}
