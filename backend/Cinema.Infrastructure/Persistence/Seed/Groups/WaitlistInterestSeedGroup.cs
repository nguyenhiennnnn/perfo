using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class WaitlistInterestSeedGroup : ISeedGroup
{
    private const int MaxNowShowingInterestMovies = 3;
    private const int ComingSoonInterestPercent = 55;
    private const int NowShowingInterestPercent = 35;
    private const int SeatsReservedForNotified = 2;

    private sealed record ShowtimeRow(int ShowtimeId, DateTime StartTime, int Available);

    private sealed record CustomerRow(int UserId, DateTime CreatedAt);

    public string Name => "waitlist-interests";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;
        var settings =
            await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
            ?? new CinemaSettings();

        var customers = await db
            .Users.AsNoTracking()
            .Where(u =>
                u.RoleId == SeedUsers.CustomerRoleId
                && u.IsActive
                && u.EmailConfirmed
                && u.CustomerProfile != null
            )
            .OrderBy(u => u.UserId)
            .Select(u => new CustomerRow(u.UserId, u.CreatedAt))
            .Take(12)
            .ToListAsync(cancellationToken);
        if (customers.Count == 0)
        {
            context.Logger.LogWarning("Skip seeding waitlist and interests: no customers.");
            return;
        }

        var entries = await SeedWaitlistAsync(db, settings, customers, now, context.Logger, cancellationToken);
        db.ChangeTracker.Clear();
        var interests = await SeedInterestsAsync(db, customers, now, cancellationToken);

        context.Logger.LogInformation(
            "Waitlist and interests seeded: {Entries} waitlist entries, {Interests} movie interests.",
            entries,
            interests
        );
    }

    private static async Task<int> SeedWaitlistAsync(
        AppDbContext db,
        CinemaSettings settings,
        List<CustomerRow> customers,
        DateTime now,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (customers.Count < 3 || await db.WaitlistEntries.AnyAsync(cancellationToken))
            return 0;

        var upcomingRows = await db
            .Showtimes.AsNoTracking()
            .WherePublicKind()
            .Where(s => s.Status == ShowtimeStatus.Scheduled && s.StartTime > now.AddHours(1))
            .Select(s => new
            {
                s.ShowtimeId,
                s.StartTime,
                Available = db.ShowtimeSeats.Count(ss =>
                    ss.ShowtimeId == s.ShowtimeId && ss.Status == ShowtimeSeatStatus.Available
                ),
            })
            .OrderBy(s => s.Available)
            .ThenBy(s => s.StartTime)
            .Take(60)
            .ToListAsync(cancellationToken);
        var upcoming = upcomingRows
            .Select(s => new ShowtimeRow(s.ShowtimeId, s.StartTime, s.Available))
            .ToList();
        var past = await db
            .Showtimes.AsNoTracking()
            .WherePublicKind()
            .Where(s =>
                s.Status != ShowtimeStatus.Cancelled
                && s.StartTime <= now.AddHours(-1)
                && s.StartTime > now.AddDays(-7)
            )
            .OrderByDescending(s => s.StartTime)
            .Select(s => new ShowtimeRow(s.ShowtimeId, s.StartTime, 0))
            .Take(1)
            .ToListAsync(cancellationToken);

        var maxSeats = Math.Max(settings.MaxSeatsPerBooking, 1);
        var priority = Math.Max(settings.WaitlistPriorityMinutes, 1);
        var used = new HashSet<int>();
        var entries = new List<WaitlistEntry>();

        var scarce = upcoming.FirstOrDefault(s => s.Available < maxSeats);
        if (scarce is not null)
        {
            used.Add(scarce.ShowtimeId);
            var first = scarce.Available + 1;
            var second = Math.Min(scarce.Available + 2, maxSeats);
            var baseAt = now.AddHours(-6);
            entries.Add(
                Entry(scarce, customers[0], first, false, 1, WaitlistStatus.Waiting, baseAt)
            );
            entries.Add(
                Entry(
                    scarce,
                    customers[1],
                    second,
                    true,
                    2,
                    WaitlistStatus.Waiting,
                    baseAt.AddMinutes(25)
                )
            );
            var withdrawn = Entry(
                scarce,
                customers[2],
                first,
                false,
                3,
                WaitlistStatus.Withdrawn,
                baseAt.AddMinutes(50)
            );
            withdrawn.ClosedAt = withdrawn.CreatedAt.AddMinutes(90);
            entries.Add(withdrawn);
        }
        else
            logger.LogWarning(
                "Waitlist: no upcoming showtime with fewer than {Max} free seats, skipped waiting entries.",
                maxSeats
            );

        var notifiedShowtime = upcoming.FirstOrDefault(s =>
            !used.Contains(s.ShowtimeId)
            && s.Available >= SeatsReservedForNotified
            && s.StartTime > now.AddMinutes(priority + 30)
        );
        var blocks = new List<SeatBlock>();
        if (notifiedShowtime is not null)
        {
            used.Add(notifiedShowtime.ShowtimeId);
            var seats = await db
                .ShowtimeSeats.Where(ss =>
                    ss.ShowtimeId == notifiedShowtime.ShowtimeId
                    && ss.Status == ShowtimeSeatStatus.Available
                )
                .OrderBy(ss => ss.ShowtimeSeatId)
                .Take(SeatsReservedForNotified)
                .ToListAsync(cancellationToken);

            var baseAt = now.AddHours(-5);
            var notifiedAt = now.AddMinutes(-Math.Min(2, priority / 2));
            var notified = Entry(
                notifiedShowtime,
                customers[0],
                SeatsReservedForNotified,
                false,
                1,
                WaitlistStatus.Notified,
                baseAt
            );
            notified.NotifiedAt = notifiedAt;
            notified.PriorityExpiresAt = Min(notifiedAt.AddMinutes(priority), notifiedShowtime.StartTime);
            entries.Add(notified);
            entries.Add(
                Entry(
                    notifiedShowtime,
                    customers[1],
                    4,
                    false,
                    2,
                    WaitlistStatus.Waiting,
                    baseAt.AddMinutes(30)
                )
            );

            foreach (var seat in seats)
            {
                seat.Status = ShowtimeSeatStatus.Blocked;
                blocks.Add(
                    new SeatBlock
                    {
                        ShowtimeId = seat.ShowtimeId,
                        ShowtimeSeatId = seat.ShowtimeSeatId,
                        Type = SeatBlockType.WaitlistReserve,
                        Reason = Messages.SeatBlock_WaitlistReserveReason,
                        ExpiresAt = notified.PriorityExpiresAt,
                        WaitlistEntry = notified,
                        CreatedAt = notifiedAt,
                    }
                );
            }
        }
        else
            logger.LogWarning("Waitlist: no showtime suitable for a notified entry, skipped it.");

        var heldShowtime = upcoming.FirstOrDefault(s => !used.Contains(s.ShowtimeId));
        if (heldShowtime is not null)
        {
            var heldNotifiedAt = now.AddMinutes(-5);
            var held = Entry(
                heldShowtime,
                customers[2],
                2,
                true,
                1,
                WaitlistStatus.Held,
                now.AddHours(-4)
            );
            held.NotifiedAt = heldNotifiedAt;
            held.PriorityExpiresAt = Min(heldNotifiedAt.AddMinutes(priority), heldShowtime.StartTime);
            entries.Add(held);
        }
        else
            logger.LogWarning("Waitlist: no showtime left for a held entry, skipped it.");

        if (past.Count > 0)
        {
            var ended = past[0];
            var baseAt = ended.StartTime.AddHours(-6);
            var closedWaiting = Entry(
                ended,
                customers[0],
                3,
                false,
                1,
                WaitlistStatus.Closed,
                baseAt
            );
            closedWaiting.ClosedAt = ended.StartTime;
            var closedNotified = Entry(
                ended,
                customers[1],
                2,
                true,
                2,
                WaitlistStatus.Closed,
                baseAt.AddMinutes(20)
            );
            closedNotified.NotifiedAt = ended.StartTime.AddMinutes(-40);
            closedNotified.PriorityExpiresAt = closedNotified.NotifiedAt.Value.AddMinutes(priority);
            closedNotified.ClosedAt = ended.StartTime;
            entries.AddRange([closedWaiting, closedNotified]);
        }
        else
            logger.LogWarning("Waitlist: no recent finished showtime, skipped closed entries.");

        if (entries.Count == 0)
            return 0;

        db.WaitlistEntries.AddRange(entries);
        db.SeatBlocks.AddRange(blocks);
        await db.SaveChangesAsync(cancellationToken);
        return entries.Count;
    }

    private static WaitlistEntry Entry(
        ShowtimeRow showtime,
        CustomerRow customer,
        int seatCount,
        bool requireAdjacent,
        int position,
        WaitlistStatus status,
        DateTime createdAt
    ) =>
        new()
        {
            ShowtimeId = showtime.ShowtimeId,
            UserId = customer.UserId,
            SeatCount = seatCount,
            RequireAdjacent = requireAdjacent,
            Position = position,
            Status = status,
            CreatedAt = createdAt < customer.CreatedAt ? customer.CreatedAt.AddHours(1) : createdAt,
        };

    private static async Task<int> SeedInterestsAsync(
        AppDbContext db,
        List<CustomerRow> customers,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var movies = await db
            .Movies.AsNoTracking()
            .Where(m => m.Status != MovieStatus.Ended)
            .Select(m => new { m.MovieId, m.Status })
            .ToListAsync(cancellationToken);
        var chosen = movies
            .Where(m => m.Status == MovieStatus.ComingSoon)
            .Concat(
                movies
                    .Where(m => m.Status == MovieStatus.NowShowing)
                    .OrderByDescending(m => m.MovieId)
                    .Take(MaxNowShowingInterestMovies)
            )
            .ToList();
        if (chosen.Count == 0)
            return 0;

        var movieIds = chosen.Select(m => m.MovieId).ToList();
        var openedAt = (
            await db
                .Showtimes.AsNoTracking()
                .WherePublicKind()
                .Where(s => movieIds.Contains(s.MovieId))
                .GroupBy(s => s.MovieId)
                .Select(g => new { MovieId = g.Key, First = g.Min(s => s.CreatedAt) })
                .ToListAsync(cancellationToken)
        ).ToDictionary(x => x.MovieId, x => x.First);
        var existing = (
            await db
                .MovieInterests.AsNoTracking()
                .Select(i => new { i.UserId, i.MovieId })
                .ToListAsync(cancellationToken)
        )
            .Select(i => (i.UserId, i.MovieId))
            .ToHashSet();

        var added = new List<MovieInterest>();
        foreach (var movie in chosen)
        {
            var comingSoon = movie.Status == MovieStatus.ComingSoon;
            var opened = openedAt.TryGetValue(movie.MovieId, out var first) ? first : (DateTime?)null;
            if (!comingSoon && opened is null)
                continue;

            foreach (var customer in customers)
            {
                if (existing.Contains((customer.UserId, movie.MovieId)))
                    continue;

                var percent = comingSoon ? ComingSoonInterestPercent : NowShowingInterestPercent;
                if (SeedHash.Of(customer.UserId, movie.MovieId, 21) % 100 >= percent)
                    continue;

                var offsetDays = 1 + SeedHash.Of(customer.UserId, movie.MovieId, 22) % 14;
                var offsetMinutes = SeedHash.Of(customer.UserId, movie.MovieId, 23) % 1_440;
                var before = !comingSoon || SeedHash.Of(customer.UserId, movie.MovieId, 24) % 4 != 0;
                var createdAt =
                    opened is { } o && before
                        ? o.AddDays(-offsetDays).AddMinutes(offsetMinutes)
                        : now.AddDays(-offsetDays).AddMinutes(offsetMinutes);
                var earliest = customer.CreatedAt.AddHours(1);
                if (createdAt < earliest)
                    createdAt = earliest;
                if (createdAt > now || (!comingSoon && createdAt > opened))
                    continue;

                DateTime? notifiedAt = null;
                if (opened is { } openedValue && createdAt <= openedValue)
                    notifiedAt = Min(
                        now,
                        openedValue.AddMinutes(3 + SeedHash.Of(customer.UserId, movie.MovieId, 25) % 20)
                    );

                added.Add(
                    new MovieInterest
                    {
                        UserId = customer.UserId,
                        MovieId = movie.MovieId,
                        CreatedAt = createdAt,
                        NotifiedAt = notifiedAt,
                    }
                );
            }
        }

        if (added.Count == 0)
            return 0;

        db.MovieInterests.AddRange(added);
        await db.SaveChangesAsync(cancellationToken);
        return added.Count;
    }

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;
}
