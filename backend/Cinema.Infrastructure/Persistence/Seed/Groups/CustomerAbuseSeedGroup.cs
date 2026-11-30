using System.Security.Cryptography;
using System.Text;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class CustomerAbuseSeedGroup : ISeedGroup
{
    internal const string DemoVerificationCode = "123456";

    private const int RequiredUsers = 10;
    private const string SharedDevicePair = "seed-device-shared-01";
    private const string SharedDeviceFamily = "seed-device-shared-02";

    private static readonly string[] ReservedEmails =
    [
        SeedEmails.Customer1,
        SeedEmails.Customer2,
        SeedEmails.Customer3,
        SeedEmails.Customer4,
        SeedEmails.CustomerNew,
        SeedEmails.CustomerInactive,
        SeedEmails.CustomerUnverified,
        SeedEmails.CustomerGoogle,
    ];

    private sealed record UserRow(int UserId, DateTime CreatedAt);

    public string Name => "customer-abuse";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;

        var users = await db
            .Users.AsNoTracking()
            .Where(u =>
                u.Role.RoleName == Roles.Customer
                && u.IsActive
                && u.EmailConfirmed
                && !ReservedEmails.Contains(u.Email)
            )
            .OrderBy(u => u.UserId)
            .Select(u => new UserRow(u.UserId, u.CreatedAt))
            .Take(RequiredUsers)
            .ToListAsync(cancellationToken);
        if (users.Count < RequiredUsers)
        {
            context.Logger.LogWarning(
                "Skip seeding abuse data: need {Required} customers, found {Found}.",
                RequiredUsers,
                users.Count
            );
            return;
        }

        var adminId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (!await db.RiskSignals.AnyAsync(cancellationToken))
        {
            db.RiskSignals.AddRange(Signals(users, now));
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        if (!await db.CustomerVerifications.AnyAsync(cancellationToken))
        {
            await SeedVerificationsAsync(db, users, now, cancellationToken);
            db.ChangeTracker.Clear();
        }

        if (!await db.CustomerRestrictions.AnyAsync(cancellationToken))
        {
            db.CustomerRestrictions.AddRange(Restrictions(users, adminId, now));
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        if (!await db.CustomerDevices.AnyAsync(cancellationToken))
        {
            db.CustomerDevices.AddRange(Devices(users, now));
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        context.Logger.LogInformation(
            "Abuse data seeded: {Signals} risk signals, {Verifications} verifications, "
                + "{Restrictions} restrictions, {Devices} devices. Demo verification code: {Code}.",
            await db.RiskSignals.CountAsync(cancellationToken),
            await db.CustomerVerifications.CountAsync(cancellationToken),
            await db.CustomerRestrictions.CountAsync(cancellationToken),
            await db.CustomerDevices.CountAsync(cancellationToken),
            DemoVerificationCode
        );
    }

    private static List<RiskSignal> Signals(List<UserRow> users, DateTime now)
    {
        var signals = new List<RiskSignal>();

        Add(signals, users[0].UserId, RiskSignalType.HoldAbandoned, 5, now.AddMinutes(-13), 2);
        Add(signals, users[1].UserId, RiskSignalType.PaymentFailed, 3, now.AddMinutes(-12), 3);
        Add(signals, users[2].UserId, RiskSignalType.PaymentFailed, 3, now.AddDays(-3), 4);
        Add(signals, users[3].UserId, RiskSignalType.HoldAbandoned, 5, now.AddDays(-6), 4);
        Add(signals, users[4].UserId, RiskSignalType.PaymentFailed, 2, now.AddMinutes(-9), 2);
        Add(signals, users[4].UserId, RiskSignalType.HoldAbandoned, 2, now.AddDays(-2), 30);
        Add(signals, users[5].UserId, RiskSignalType.HoldAbandoned, 3, now.AddHours(-3), 5);

        return signals;
    }

    private static void Add(
        List<RiskSignal> signals,
        int userId,
        RiskSignalType type,
        int count,
        DateTime firstAt,
        int stepMinutes
    )
    {
        for (var i = 0; i < count; i++)
            signals.Add(
                new RiskSignal
                {
                    UserId = userId,
                    Type = type,
                    CreatedAt = firstAt.AddMinutes(i * stepMinutes),
                }
            );
    }

    private static async Task SeedVerificationsAsync(
        AppDbContext db,
        List<UserRow> users,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var waitingCode = new CustomerVerification
        {
            UserId = users[1].UserId,
            Reason = RiskSignalType.PaymentFailed,
            Status = CustomerVerificationStatus.Pending,
            CodeSentAt = now.AddMinutes(-2),
            CodeExpiresAt = now.AddMinutes(8),
            FailedAttempts = 1,
            CreatedAt = now.AddMinutes(-10),
        };

        db.CustomerVerifications.AddRange(
            new CustomerVerification
            {
                UserId = users[0].UserId,
                Reason = RiskSignalType.HoldAbandoned,
                Status = CustomerVerificationStatus.Pending,
                CreatedAt = now.AddMinutes(-4),
            },
            waitingCode,
            Verified(users[2].UserId, RiskSignalType.PaymentFailed, now.AddDays(-3), 0),
            Verified(users[3].UserId, RiskSignalType.HoldAbandoned, now.AddDays(-6), 2)
        );
        await db.SaveChangesAsync(cancellationToken);

        waitingCode.CodeHash = HashCode(waitingCode.CustomerVerificationId, DemoVerificationCode);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static CustomerVerification Verified(
        int userId,
        RiskSignalType reason,
        DateTime createdAt,
        int failedAttempts
    ) =>
        new()
        {
            UserId = userId,
            Reason = reason,
            Status = CustomerVerificationStatus.Verified,
            CodeSentAt = createdAt.AddMinutes(1),
            CodeExpiresAt = createdAt.AddMinutes(11),
            FailedAttempts = failedAttempts,
            CreatedAt = createdAt,
            VerifiedAt = createdAt.AddMinutes(5),
        };

    private static List<CustomerRestriction> Restrictions(
        List<UserRow> users,
        int? adminId,
        DateTime now
    ) =>
        [
            new()
            {
                UserId = users[5].UserId,
                Reason = CustomerRestrictionReason.ExpiredOrderStreak,
                Status = CustomerRestrictionStatus.Expired,
                ExpiredOrderCount = 3,
                StartedAt = now.AddDays(-9),
                ExpiresAt = now.AddDays(-9).AddMinutes(60),
            },
            new()
            {
                UserId = users[5].UserId,
                Reason = CustomerRestrictionReason.ExpiredOrderStreak,
                Status = CustomerRestrictionStatus.Active,
                ExpiredOrderCount = 3,
                StartedAt = now.AddMinutes(-20),
                ExpiresAt = now.AddMinutes(40),
            },
            new()
            {
                UserId = users[6].UserId,
                Reason = CustomerRestrictionReason.ExpiredOrderStreak,
                Status = CustomerRestrictionStatus.Lifted,
                ExpiredOrderCount = 4,
                StartedAt = now.AddDays(-2),
                ExpiresAt = now.AddDays(-2).AddMinutes(60),
                LiftedAt = now.AddDays(-2).AddMinutes(15),
                LiftedByUserId = adminId,
            },
            new()
            {
                UserId = users[7].UserId,
                Reason = CustomerRestrictionReason.ExpiredOrderStreak,
                Status = CustomerRestrictionStatus.Expired,
                ExpiredOrderCount = 3,
                StartedAt = now.AddDays(-5),
                ExpiresAt = now.AddDays(-5).AddMinutes(60),
            },
        ];

    private static List<CustomerDevice> Devices(List<UserRow> users, DateTime now)
    {
        var devices = new List<CustomerDevice>();
        for (var i = 0; i < users.Count; i++)
        {
            var user = users[i];
            var firstSeen = Min(user.CreatedAt.AddHours(1), now.AddHours(-1));
            devices.Add(
                new CustomerDevice
                {
                    UserId = user.UserId,
                    DeviceId = $"seed-device-user-{user.UserId}",
                    FirstSeenAt = firstSeen,
                    LastSeenAt = Min(firstSeen.AddDays(1 + i), now),
                }
            );
        }

        AddShared(devices, SharedDevicePair, [users[6], users[7]], now);
        AddShared(devices, SharedDeviceFamily, [users[0], users[8], users[9]], now);
        return devices;
    }

    private static void AddShared(
        List<CustomerDevice> devices,
        string deviceId,
        UserRow[] users,
        DateTime now
    )
    {
        foreach (var user in users)
        {
            var firstSeen = Min(user.CreatedAt.AddHours(2), now.AddHours(-2));
            devices.Add(
                new CustomerDevice
                {
                    UserId = user.UserId,
                    DeviceId = deviceId,
                    FirstSeenAt = firstSeen,
                    LastSeenAt = Min(firstSeen.AddDays(3), now),
                }
            );
        }
    }

    private static string HashCode(int verificationId, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{verificationId}:{code}")));

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
