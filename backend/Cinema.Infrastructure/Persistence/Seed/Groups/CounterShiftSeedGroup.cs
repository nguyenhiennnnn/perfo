using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class CounterShiftSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260301;
    private const int VarianceChancePercent = 40;
    private const int ChunkSize = 1000;

    private static readonly TimeOnly DefaultOpening = new(8, 0);
    private static readonly TimeOnly EveningStart = new(16, 0);
    private static readonly TimeOnly EveningEnd = new(23, 50);

    private static readonly decimal[] OpeningCashes = [2_000_000m, 3_000_000m, 5_000_000m, 1_500_000m];

    private static readonly decimal[] Variances =
    [
        -100_000m,
        -50_000m,
        -20_000m,
        -10_000m,
        10_000m,
        20_000m,
        50_000m,
    ];

    private static readonly string[] ShortNotes =
    [
        "Thiếu tiền khi đối soát cuối ca, nghi thối nhầm tiền lẻ.",
        "Thiếu tiền so với sổ, đã nhắc nhân viên kiểm tra lại.",
        "Kết ca thiếu tiền lẻ, đã ghi nhận.",
    ];

    private static readonly string[] OverNotes =
    [
        "Thừa tiền khi đối soát cuối ca, có thể khách chưa nhận tiền thối.",
        "Thừa tiền so với sổ, đã ghi nhận.",
    ];

    public string Name => "counter-shifts";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        if (await db.CounterShifts.AnyAsync(cancellationToken))
            return;

        var cinema = await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var opening = cinema?.OpeningTime;
        var closing = cinema?.ClosingTime;
        var now = DateTime.UtcNow;
        var today = BusinessDay.Of(now, opening, closing);

        var members = await LoadMembersAsync(db, cancellationToken);
        if (members.Count == 0)
        {
            context.Logger.LogInformation("Skip seeding counter shifts: no counter orders or cash payments.");
            return;
        }

        var plans = members
            .GroupBy(m =>
            {
                var day = BusinessDay.Of(m.KeyAt, opening, closing);
                var part = day >= today ? 0 : TimeOnly.FromDateTime(BusinessTime.ToLocal(m.KeyAt)) >= EveningStart ? 1 : 0;
                return (EmployeeId: m.EmployeeId, Day: day, Part: part);
            })
            .Select(g => new ShiftPlan(g.Key.EmployeeId, g.Key.Day, g.Key.Part, g.ToList()))
            .OrderBy(p => p.Day)
            .ThenBy(p => p.Part)
            .ThenBy(p => p.EmployeeId)
            .ToList();

        var openPlan = plans
            .Where(p => p.Day >= today)
            .OrderByDescending(p => p.Members.Max(m => m.At))
            .FirstOrDefault();
        if (openPlan is null)
        {
            var fallbackEmployeeId = await db
                .Employees.AsNoTracking()
                .Where(e => e.IsActive && e.User.IsActive)
                .OrderBy(e => e.User.Email == SeedEmails.Employee ? 0 : 1)
                .ThenBy(e => e.EmployeeId)
                .Select(e => (int?)e.EmployeeId)
                .FirstOrDefaultAsync(cancellationToken);
            if (fallbackEmployeeId is { } employeeId)
            {
                openPlan = new ShiftPlan(employeeId, today, 0, []);
                plans.Add(openPlan);
            }
        }

        var random = new Random(RandomSeed);
        var shifts = new List<(CounterShift Shift, ShiftPlan Plan)>(plans.Count);
        var closedIndex = 0;
        for (var i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var isOpen = ReferenceEquals(plan, openPlan);
            var shift = Build(plan, isOpen, closedIndex, i, now, opening, closing, random);
            if (!isOpen)
                closedIndex++;
            shifts.Add((shift, plan));
        }

        db.CounterShifts.AddRange(shifts.Select(s => s.Shift));
        await db.SaveChangesAsync(cancellationToken);

        foreach (var (shift, plan) in shifts)
            await AssignAsync(db, shift.CounterShiftId, plan, cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Shifts} counter shifts ({Open} open), assigned {Orders} orders and {Transactions} cash transactions.",
            shifts.Count,
            shifts.Count(s => s.Shift.Status == CounterShiftStatus.Open),
            members.Count(m => m.OrderId is not null),
            members.Count(m => m.TransactionId is not null)
        );
    }

    private static CounterShift Build(
        ShiftPlan plan,
        bool isOpen,
        int closedIndex,
        int index,
        DateTime now,
        TimeOnly? opening,
        TimeOnly? closing,
        Random random
    )
    {
        var dayStart = BusinessDay.StartUtc(plan.Day, opening, closing);
        var dayEnd = BusinessDay.EndUtc(plan.Day, opening, closing);
        var isToday = plan.Day >= BusinessDay.Of(now, opening, closing);
        var first = plan.Members.Count > 0 ? plan.Members.Min(m => m.At) : now.AddMinutes(-30);
        var last = plan.Members.Count > 0 ? plan.Members.Max(m => m.At) : first;

        var nominalOpen = BusinessTime.ToUtc(
            plan.Day,
            plan.Part == 0 ? opening ?? DefaultOpening : EveningStart
        );
        var openedAt =
            plan.Part == 0
                ? nominalOpen.AddMinutes(-random.Next(0, 10))
                : nominalOpen.AddMinutes(random.Next(0, 5));
        openedAt = Min(openedAt, first.AddMinutes(-1));
        if (isToday)
            openedAt = Min(openedAt, now.AddMinutes(-1));
        openedAt = Max(openedAt, dayStart);

        var shift = new CounterShift
        {
            EmployeeId = plan.EmployeeId,
            OpenedAt = openedAt,
            OpeningCash = OpeningCashes[index % OpeningCashes.Length],
        };

        if (isOpen)
        {
            shift.Status = CounterShiftStatus.Open;
            return shift;
        }

        DateTime closedAt;
        if (isToday)
        {
            var candidate = last.AddMinutes(random.Next(5, 90));
            closedAt = candidate > now ? Max(now, last) : candidate;
        }
        else
        {
            var nominalClose =
                plan.Part == 0
                    ? BusinessTime.ToUtc(plan.Day, EveningStart).AddMinutes(-5 - random.Next(0, 5))
                    : BusinessTime.ToUtc(plan.Day, EveningEnd).AddMinutes(random.Next(0, 10));
            closedAt = Max(nominalClose, last.AddMinutes(1));
            closedAt = Min(closedAt, dayEnd.AddMinutes(-1));
            closedAt = Max(closedAt, last);
        }

        closedAt = Max(closedAt, openedAt);

        var collected = plan.Members.Sum(m => m.Collected);
        var refunded = plan.Members.Sum(m => m.Refunded);
        var change = plan.Members.Sum(m => m.Change);
        var expected = shift.OpeningCash + collected - refunded - change;

        var variance = random.Next(100) < VarianceChancePercent
            ? Variances[random.Next(Variances.Length)]
            : 0m;
        if (closedIndex == 1 && variance == 0m)
            variance = -20_000m;

        var counted = Math.Max(0m, expected + variance);
        variance = counted - expected;

        shift.Status = CounterShiftStatus.Closed;
        shift.ClosedAt = closedAt;
        shift.ExpectedCash = expected;
        shift.CountedCash = counted;
        shift.Variance = variance;
        shift.Note = variance switch
        {
            0m => null,
            < 0m => ShortNotes[random.Next(ShortNotes.Length)],
            _ => OverNotes[random.Next(OverNotes.Length)],
        };
        return shift;
    }

    private static async Task AssignAsync(
        AppDbContext db,
        int counterShiftId,
        ShiftPlan plan,
        CancellationToken cancellationToken
    )
    {
        var shiftId = (int?)counterShiftId;

        foreach (
            var chunk in plan
                .Members.Where(m => m.OrderId is not null)
                .Select(m => m.OrderId!.Value)
                .Chunk(ChunkSize)
        )
        {
            await db
                .Orders.Where(o => chunk.Contains(o.OrderId))
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.CounterShiftId, shiftId), cancellationToken);
        }

        foreach (
            var chunk in plan
                .Members.Where(m => m.TransactionId is not null)
                .Select(m => m.TransactionId!.Value)
                .Chunk(ChunkSize)
        )
        {
            await db
                .PaymentTransactions.Where(t => chunk.Contains(t.PaymentTransactionId))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterShiftId, shiftId), cancellationToken);
        }
    }

    private static async Task<List<Member>> LoadMembersAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var employeeByUser = await db
            .Employees.AsNoTracking()
            .ToDictionaryAsync(e => e.UserId, e => e.EmployeeId, cancellationToken);

        var orders = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Channel == SalesChannel.Counter
                && o.CreatedByEmployeeId != null
                && o.CounterShiftId == null
            )
            .Select(o => new
            {
                o.OrderId,
                EmployeeId = o.CreatedByEmployeeId ?? 0,
                o.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        var transactions = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Method == PaymentMethod.Cash
                && t.Status == PaymentStatus.Success
                && t.CounterShiftId == null
            )
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.Type,
                t.Amount,
                t.AmountReceived,
                t.ChangeGiven,
                t.PerformedByUserId,
                At = t.CompletedAt ?? t.CreatedAt,
                OrderEmployeeId = t.Order.CreatedByEmployeeId,
                OrderChannel = t.Order.Channel,
                OrderCreatedAt = t.Order.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        var members = new List<Member>(orders.Count + transactions.Count);
        foreach (var o in orders)
            members.Add(new Member(o.EmployeeId, o.CreatedAt, o.CreatedAt, o.OrderId, null, 0m, 0m, 0m));

        foreach (var t in transactions)
        {
            int? performerEmployeeId =
                t.PerformedByUserId is { } userId && employeeByUser.TryGetValue(userId, out var id)
                    ? id
                    : null;

            if (t.Type == PaymentTransactionType.Charge)
            {
                var orderOwned = t.OrderChannel == SalesChannel.Counter && t.OrderEmployeeId is not null;
                var employeeId = (orderOwned ? t.OrderEmployeeId : null) ?? performerEmployeeId;
                if (employeeId is null)
                    continue;

                members.Add(
                    new Member(
                        employeeId.Value,
                        orderOwned ? t.OrderCreatedAt : t.At,
                        t.At,
                        null,
                        t.PaymentTransactionId,
                        t.AmountReceived ?? t.Amount,
                        0m,
                        t.ChangeGiven ?? 0m
                    )
                );
            }
            else if (t.Type == PaymentTransactionType.Refund && performerEmployeeId is { } refunder)
            {
                members.Add(
                    new Member(refunder, t.At, t.At, null, t.PaymentTransactionId, 0m, t.Amount, 0m)
                );
            }
        }

        return members;
    }

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;

    private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;

    private sealed record Member(
        int EmployeeId,
        DateTime KeyAt,
        DateTime At,
        int? OrderId,
        int? TransactionId,
        decimal Collected,
        decimal Refunded,
        decimal Change
    );

    private sealed record ShiftPlan(int EmployeeId, DateOnly Day, int Part, List<Member> Members);
}
