using Cinema.Application.Services.Rooms;
using Cinema.Application.Services.Showtimes;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed partial class ShowtimeRoomChangeSeedGroup : ISeedGroup
{
    private const int MaxCandidates = 12;
    private const int NoticeDelayMinutes = 2;
    private const int MinChangeGapMinutes = 30;
    private const int ChangeLeadMinutes = 10;

    private enum ScreenMatch
    {
        Same,
        Different,
    }

    private sealed record ChangeSpec(ScreenMatch Screen, string Note);

    private sealed record RoomInfo(int RoomId, string Name, int? ScreenTypeId);

    private sealed record Candidate(
        int ShowtimeId,
        int RoomId,
        DateTime StartTime,
        DateTime EndTime,
        decimal BasePrice
    );

    private sealed record SourceSeat(
        int ShowtimeSeatId,
        int SeatId,
        ShowtimeSeatStatus Status,
        string Row,
        int Number,
        int? SeatTypeId,
        bool IsCouple,
        Guid? CoupleId,
        decimal Multiplier,
        bool HasOrders
    )
    {
        public bool Required => Status == ShowtimeSeatStatus.Booked || HasOrders;
    }

    private sealed record TargetSeat(
        int SeatId,
        string Row,
        int Number,
        int? SeatTypeId,
        bool IsCouple,
        Guid? CoupleId,
        decimal Multiplier
    );

    private sealed record AffectedOrder(
        int OrderId,
        int? UserId,
        bool HasEmail,
        DateTime ReferenceAt
    );

    private sealed record DueSeed(
        int OrderId,
        int OrderLineId,
        int FromSeatId,
        int ToSeatId,
        decimal Amount,
        RoomChangeRefundStatus Status
    );

    private sealed record PlanOptions(
        IReadOnlyDictionary<int, int> Overrides,
        DateTime LatestChange,
        DateTime? FixedChangedAt
    );

    private sealed record Plan(
        Candidate Showtime,
        RoomInfo Target,
        IReadOnlyList<SourceSeat> Sources,
        IReadOnlyList<TargetSeat> Targets,
        IReadOnlyList<RemapResult> Mappings,
        IReadOnlyList<AffectedOrder> Orders,
        int Inexact,
        DateTime ChangedAt,
        IReadOnlyList<DueSeed>? Dues = null,
        IReadOnlySet<int>? KeepPriceSeatIds = null
    );

    private static readonly ChangeSpec[] Specs =
    [
        new(
            ScreenMatch.Same,
            "Đổi sang phòng cùng loại màn hình do máy chiếu phòng cũ gặp sự cố, ghế giữ nguyên hạng"
        ),
        new(
            ScreenMatch.Different,
            "Đổi sang phòng khác loại màn hình do phòng cũ bảo trì hệ thống âm thanh, ghế giữ nguyên hạng"
        ),
    ];

    public string Name => "showtime-room-changes";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        var db = context.Db;
        var rooms = await db
            .CinemaRooms.AsNoTracking()
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomId)
            .Select(r => new RoomInfo(r.RoomId, r.RoomName, r.ScreenTypeId))
            .ToListAsync(cancellationToken);
        if (rooms.Count < 2)
            return;

        var usedShowtimeIds = new HashSet<int>();
        var seeded = 0;
        foreach (var spec in Specs)
        {
            if (await db.ShowtimeRoomChanges.AnyAsync(x => x.Note == spec.Note, cancellationToken))
                continue;

            var plan = await PlanAsync(c, rooms, spec, usedShowtimeIds);
            if (plan is null)
            {
                context.Logger.LogWarning(
                    "Skip seeding {Screen} room change: no suitable showtime with confirmed orders.",
                    spec.Screen
                );
                continue;
            }

            await ApplyAsync(c, plan, spec.Note);
            usedShowtimeIds.Add(plan.Showtime.ShowtimeId);
            seeded++;
        }

        seeded += await SeedDowngradeAsync(c, rooms, usedShowtimeIds);

        if (seeded > 0)
            context.Logger.LogInformation("Seeded {Count} showtime room changes.", seeded);
    }

    private static async Task<Plan?> PlanAsync(
        OrderSeedContext c,
        IReadOnlyList<RoomInfo> rooms,
        ChangeSpec spec,
        HashSet<int> usedShowtimeIds
    )
    {
        var candidates = await LoadCandidatesAsync(c, usedShowtimeIds);

        Plan? best = null;
        foreach (var candidate in candidates)
        {
            var current = rooms.FirstOrDefault(r => r.RoomId == candidate.RoomId);
            if (current is null)
                continue;

            var targets = rooms.Where(r =>
                r.RoomId != current.RoomId
                && (spec.Screen == ScreenMatch.Same) == (r.ScreenTypeId == current.ScreenTypeId)
            );
            foreach (var target in targets)
            {
                var plan = await TryPlanAsync(c, candidate, target);
                if (plan is null)
                    continue;

                if (best is null || plan.Inexact < best.Inexact)
                    best = plan;

                if (best.Inexact == 0)
                    return best;
            }
        }

        return best;
    }

    private static async Task<List<Candidate>> LoadCandidatesAsync(
        OrderSeedContext c,
        HashSet<int> usedShowtimeIds
    )
    {
        var db = c.Db;
        var windowStart = c.Now.AddMinutes(45);
        var windowEnd = c.Now.AddDays(3);

        var rows = await db
            .Showtimes.AsNoTracking()
            .Where(s =>
                s.Kind == ShowtimeKind.Regular
                && s.Status == ShowtimeStatus.Scheduled
                && s.RoomRentalRequestId == null
                && s.StartTime > windowStart
                && s.StartTime <= windowEnd
                && !db.ShowtimeRoomChanges.Any(r => r.ShowtimeId == s.ShowtimeId)
                && !s.ShowtimeSeats.Any(ss => ss.Status == ShowtimeSeatStatus.Held)
                && s.OrderLines.Any(l =>
                    l.LineType == OrderLineType.Ticket && l.Order.Status == OrderStatus.Confirmed
                )
            )
            .OrderBy(s => s.StartTime)
            .Select(s => new Candidate(
                s.ShowtimeId,
                s.RoomId,
                s.StartTime,
                s.EndTime,
                s.BasePrice
            ))
            .Take(MaxCandidates * 3)
            .ToListAsync(c.Token);
        return rows.Where(x => !usedShowtimeIds.Contains(x.ShowtimeId))
            .Take(MaxCandidates)
            .ToList();
    }

    private static async Task<Plan?> TryPlanAsync(
        OrderSeedContext c,
        Candidate candidate,
        RoomInfo target,
        PlanOptions? options = null
    )
    {
        var db = c.Db;
        var token = c.Token;

        if (
            await db.HasOverlapAsync(
                target.RoomId,
                candidate.StartTime,
                candidate.EndTime,
                candidate.ShowtimeId,
                token
            )
        )
            return null;

        if (await db.HasClosureAsync(target.RoomId, candidate.StartTime, candidate.EndTime, token))
            return null;

        var orderedSeatIds = (
            await db
                .OrderLines.AsNoTracking()
                .Where(l => l.ShowtimeId == candidate.ShowtimeId && l.ShowtimeSeatId != null)
                .Select(l => l.ShowtimeSeatId!.Value)
                .Distinct()
                .ToListAsync(token)
        ).ToHashSet();

        var sources = (
            await db
                .ShowtimeSeats.AsNoTracking()
                .Where(ss => ss.ShowtimeId == candidate.ShowtimeId)
                .Select(ss => new
                {
                    ss.ShowtimeSeatId,
                    ss.SeatId,
                    ss.Status,
                    Row = ss.Seat.SeatRow,
                    Number = ss.Seat.SeatNumber,
                    ss.Seat.SeatTypeId,
                    IsCouple = ss.Seat.SeatType != null && ss.Seat.SeatType.IsCouple,
                    ss.Seat.CoupleId,
                    Multiplier = ss.Seat.SeatType != null ? ss.Seat.SeatType.PriceMultiplier : 1m,
                })
                .ToListAsync(token)
        )
            .Select(x => new SourceSeat(
                x.ShowtimeSeatId,
                x.SeatId,
                x.Status,
                x.Row,
                x.Number,
                x.SeatTypeId,
                x.IsCouple,
                x.CoupleId,
                x.Multiplier,
                orderedSeatIds.Contains(x.ShowtimeSeatId)
            ))
            .ToList();

        if (
            sources.Any(s =>
                s.Status == ShowtimeSeatStatus.Held
                || (s.Status == ShowtimeSeatStatus.Blocked && s.HasOrders)
                || (s.Status == ShowtimeSeatStatus.Booked && !s.HasOrders)
            )
        )
            return null;

        var targets = (
            await db
                .Seats.AsNoTracking()
                .Where(s => s.RoomId == target.RoomId && s.IsActive && !s.IsAisle)
                .Select(s => new
                {
                    s.SeatId,
                    Row = s.SeatRow,
                    Number = s.SeatNumber,
                    s.SeatTypeId,
                    IsCouple = s.SeatType != null && s.SeatType.IsCouple,
                    s.CoupleId,
                    Multiplier = s.SeatType != null ? s.SeatType.PriceMultiplier : 1m,
                })
                .ToListAsync(token)
        )
            .Select(x => new TargetSeat(
                x.SeatId,
                x.Row,
                x.Number,
                x.SeatTypeId,
                x.IsCouple,
                x.CoupleId,
                x.Multiplier
            ))
            .ToList();

        var required = sources.Count(s => s.Required);
        if (required == 0 || required > targets.Count)
            return null;

        var mappings = ShowtimeSeatRemapper.Map(
            [
                .. sources.Select(s => new RemapSourceSeat(
                    s.ShowtimeSeatId,
                    s.Row,
                    s.Number,
                    s.SeatTypeId,
                    s.IsCouple,
                    s.CoupleId,
                    s.Required
                )),
            ],
            [
                .. targets.Select(t => new RemapTargetSeat(
                    t.SeatId,
                    t.Row,
                    t.Number,
                    t.SeatTypeId,
                    t.IsCouple,
                    t.CoupleId
                )),
            ],
            options?.Overrides ?? new Dictionary<int, int>()
        );

        var sourcesById = sources.ToDictionary(s => s.ShowtimeSeatId);
        var targetsById = targets.ToDictionary(t => t.SeatId);

        if (mappings.Any(m => m.TargetId is null && sourcesById[m.SourceId].Required))
            return null;

        if (HasBrokenCouples(mappings, sourcesById, targetsById))
            return null;

        if (
            options is null
            && await HasDowngradeAsync(
                db,
                candidate.ShowtimeId,
                mappings,
                sourcesById,
                targetsById,
                token
            )
        )
            return null;

        var orders = (
            await db
                .Orders.AsNoTracking()
                .Where(o =>
                    o.Status == OrderStatus.Confirmed
                    && o.Lines.Any(l =>
                        l.LineType == OrderLineType.Ticket && l.ShowtimeId == candidate.ShowtimeId
                    )
                )
                .OrderBy(o => o.OrderId)
                .Select(o => new
                {
                    o.OrderId,
                    o.UserId,
                    Email = o.User != null ? o.User.Email : null,
                    o.CreatedAt,
                    LastPaidAt = o
                        .PaymentTransactions.Where(t =>
                            t.Type == PaymentTransactionType.Charge
                            && t.Status == PaymentStatus.Success
                            && t.CompletedAt != null
                        )
                        .Max(t => t.CompletedAt),
                })
                .ToListAsync(token)
        )
            .Select(o => new AffectedOrder(
                o.OrderId,
                o.UserId,
                !string.IsNullOrEmpty(o.Email),
                o.LastPaidAt ?? o.CreatedAt
            ))
            .ToList();
        if (orders.Count == 0)
            return null;

        var reference = orders.Max(o => o.ReferenceAt);
        var earliest = reference.AddMinutes(MinChangeGapMinutes);
        var latest = options?.LatestChange ?? c.Now.AddMinutes(-ChangeLeadMinutes);
        var changedAt = options?.FixedChangedAt ?? (earliest <= latest ? earliest : latest);
        if (changedAt <= reference)
            return null;

        var inexact = mappings.Count(m =>
            m.TargetId is not null
            && sourcesById[m.SourceId].Required
            && m.Kind != SeatMatchKind.Exact
        );

        return new Plan(
            candidate,
            target,
            sources,
            targets,
            mappings,
            orders,
            inexact,
            changedAt
        );
    }

    private static async Task<bool> HasDowngradeAsync(
        AppDbContext db,
        int showtimeId,
        IReadOnlyList<RemapResult> mappings,
        IReadOnlyDictionary<int, SourceSeat> sourcesById,
        IReadOnlyDictionary<int, TargetSeat> targetsById,
        CancellationToken cancellationToken
    )
    {
        var lines = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Ticket
                && l.ShowtimeId == showtimeId
                && l.ShowtimeSeatId != null
                && l.Order.Status == OrderStatus.Confirmed
                && l.Quantity > l.RefundedQuantity
            )
            .Select(l => new
            {
                ShowtimeSeatId = l.ShowtimeSeatId!.Value,
                l.PaidAmount,
                l.RefundedAmount,
            })
            .ToListAsync(cancellationToken);

        var targetBySource = mappings
            .Where(m => m.TargetId is not null)
            .ToDictionary(m => m.SourceId, m => m.TargetId!.Value);

        foreach (var line in lines)
        {
            if (
                !targetBySource.TryGetValue(line.ShowtimeSeatId, out var targetSeatId)
                || !sourcesById.TryGetValue(line.ShowtimeSeatId, out var source)
            )
                continue;

            if (
                line.PaidAmount - line.RefundedAmount > 0m
                && targetsById[targetSeatId].Multiplier < source.Multiplier
            )
                return true;
        }

        return false;
    }

    private static bool HasBrokenCouples(
        IReadOnlyList<RemapResult> mappings,
        IReadOnlyDictionary<int, SourceSeat> sourcesById,
        IReadOnlyDictionary<int, TargetSeat> targetsById
    )
    {
        var mappedRequired = mappings
            .Where(m => m.TargetId is not null && sourcesById[m.SourceId].Required)
            .Select(m => (Source: sourcesById[m.SourceId], Target: targetsById[m.TargetId!.Value]))
            .ToList();

        if (mappedRequired.Any(x => x.Source.IsCouple != x.Target.IsCouple))
            return true;

        return mappedRequired
            .Where(x => x.Source.IsCouple && x.Source.CoupleId is not null)
            .GroupBy(x => x.Source.CoupleId!.Value)
            .Any(g => g.Select(x => x.Target.CoupleId).Distinct().Count() != 1);
    }

    private static async Task ApplyAsync(OrderSeedContext c, Plan plan, string note)
    {
        var db = c.Db;
        var token = c.Token;
        var showtimeId = plan.Showtime.ShowtimeId;

        var showtime = await db.Showtimes.FirstAsync(s => s.ShowtimeId == showtimeId, token);
        var fromRoomId = showtime.RoomId;
        showtime.RoomId = plan.Target.RoomId;

        var seats = await db
            .ShowtimeSeats.Where(ss => ss.ShowtimeId == showtimeId)
            .ToListAsync(token);
        var seatsById = seats.ToDictionary(s => s.ShowtimeSeatId);
        var sourcesById = plan.Sources.ToDictionary(s => s.ShowtimeSeatId);
        var targetsById = plan.Targets.ToDictionary(t => t.SeatId);
        var basePrice = showtime.BasePrice;

        foreach (var mapping in plan.Mappings)
        {
            var seat = seatsById[mapping.SourceId];
            if (mapping.TargetId is { } targetSeatId)
            {
                seat.SeatId = targetSeatId;
                if (
                    seat.Status != ShowtimeSeatStatus.Booked
                    && plan.KeepPriceSeatIds?.Contains(seat.ShowtimeSeatId) != true
                )
                    seat.Price = basePrice * targetsById[targetSeatId].Multiplier;
            }
            else if (!sourcesById[mapping.SourceId].Required)
            {
                db.ShowtimeSeats.Remove(seat);
            }
        }

        var usedTargetIds = plan
            .Mappings.Where(m => m.TargetId is not null)
            .Select(m => m.TargetId!.Value)
            .ToHashSet();
        foreach (var target in plan.Targets.Where(t => !usedTargetIds.Contains(t.SeatId)))
            db.ShowtimeSeats.Add(
                new ShowtimeSeat
                {
                    ShowtimeId = showtimeId,
                    SeatId = target.SeatId,
                    Status = ShowtimeSeatStatus.Available,
                    Price = basePrice * target.Multiplier,
                }
            );

        var change = new ShowtimeRoomChange
        {
            ShowtimeId = showtimeId,
            FromRoomId = fromRoomId,
            ToRoomId = plan.Target.RoomId,
            SeatsMoved = usedTargetIds.Count,
            ChangedByUserId = c.AdminUserId,
            ChangedAt = plan.ChangedAt,
            Note = note,
        };
        foreach (var due in plan.Dues ?? [])
            change.RefundDues.Add(
                new RoomChangeRefundDue
                {
                    OrderId = due.OrderId,
                    OrderLineId = due.OrderLineId,
                    FromSeatId = due.FromSeatId,
                    ToSeatId = due.ToSeatId,
                    AmountDue = due.Amount,
                    Status = due.Status,
                    CreatedAt = plan.ChangedAt,
                }
            );
        db.ShowtimeRoomChanges.Add(change);

        var noticed = plan.Orders.Where(o => o.UserId is not null && o.HasEmail).ToList();
        foreach (var order in noticed)
            db.ShowtimeRoomChangeNotices.Add(
                new ShowtimeRoomChangeNotice
                {
                    RoomChange = change,
                    OrderId = order.OrderId,
                    SentAt = plan.ChangedAt.AddMinutes(NoticeDelayMinutes),
                }
            );

        await db.SaveChangesAsync(token);

        await RefreshPacesAsync(c, showtimeId, plan.Showtime.StartTime);

        db.ChangeTracker.Clear();
        c.Logger.LogInformation(
            "Seeded room change for showtime {ShowtimeId} to {Room}: {Seats} seats moved, {Notices} notices.",
            showtimeId,
            plan.Target.Name,
            change.SeatsMoved,
            noticed.Count
        );
    }
}
