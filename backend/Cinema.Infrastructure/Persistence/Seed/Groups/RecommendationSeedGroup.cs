using Cinema.Application.Services.Recommendations;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class RecommendationSeedGroup : ISeedGroup
{
    private const int EarlierWindowDays = 60;
    private const int MaxEarlierMovies = 4;
    private const int EarlierNoticePercent = 70;
    private const int FreshNoticeCustomers = 2;
    private const int NoticeSalt = 1501;

    private sealed record NewMovieRow(int MovieId, DateOnly ReleaseDate);

    public string Name => "recommendations";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;

        var userIds = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.UserId != null
                && o.Status == OrderStatus.Confirmed
                && o.Type == OrderType.Ticket
            )
            .Select(o => o.UserId!.Value)
            .Union(db.Reviews.AsNoTracking().Where(r => r.IsVerifiedViewer).Select(r => r.UserId))
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(cancellationToken);

        var tasteService = new CustomerTasteProfileService(db);
        foreach (var userId in userIds)
        {
            await tasteService.RebuildAsync(userId, cancellationToken);
            db.ChangeTracker.Clear();
        }

        await new MovieAffinityService(db).RefreshAsync(cancellationToken);
        db.ChangeTracker.Clear();

        var notices = await SeedIntroNoticesAsync(db, cancellationToken);
        db.ChangeTracker.Clear();

        context.Logger.LogInformation(
            "Recommendations seeded: {Profiles} taste profiles, {Signals} taste signals, "
                + "{Similarities} movie similarities, {Popularities} movie popularities, "
                + "{Notices} new intro email notices.",
            await db.CustomerTasteProfiles.CountAsync(cancellationToken),
            await db.CustomerTasteSignals.CountAsync(cancellationToken),
            await db.MovieSimilarities.CountAsync(cancellationToken),
            await db.MoviePopularities.CountAsync(cancellationToken),
            notices
        );
    }

    private static async Task<int> SeedIntroNoticesAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var now = DateTime.UtcNow;
        var today = BusinessTime.Today(now);
        var freshFrom = today.AddDays(-RecommendationWeights.NewMovieWindowDays);
        var earlierFrom = today.AddDays(-EarlierWindowDays);

        var eligible = await db
            .CustomerProfiles.AsNoTracking()
            .Where(p =>
                p.MarketingOptIn
                && p.PersonalizedRecommendations
                && p.User.IsActive
                && p.User.EmailConfirmed
            )
            .OrderBy(p => p.UserId)
            .Select(p => p.UserId)
            .ToListAsync(cancellationToken);
        if (eligible.Count == 0)
            return 0;

        var movies = (
            await db
                .Movies.AsNoTracking()
                .Where(m =>
                    m.Status == MovieStatus.NowShowing
                    && m.ReleaseDate != null
                    && m.ReleaseDate >= earlierFrom
                    && m.ReleaseDate <= today
                )
                .Select(m => new { m.MovieId, m.ReleaseDate })
                .ToListAsync(cancellationToken)
        )
            .Select(m => new NewMovieRow(m.MovieId, m.ReleaseDate!.Value))
            .OrderBy(m => m.ReleaseDate)
            .ThenBy(m => m.MovieId)
            .ToList();

        var earlier = movies
            .Where(m => m.ReleaseDate < freshFrom)
            .TakeLast(MaxEarlierMovies)
            .ToList();
        var fresh = movies.Where(m => m.ReleaseDate >= freshFrom).ToList();

        var existing = (
            await db
                .MovieIntroEmailNotices.AsNoTracking()
                .Select(n => new { n.UserId, n.MovieId })
                .ToListAsync(cancellationToken)
        )
            .Select(n => (n.UserId, n.MovieId))
            .ToHashSet();

        var rows = new List<MovieIntroEmailNotice>();

        foreach (var movie in earlier)
        {
            var start = BusinessTime.StartOfDayUtc(movie.ReleaseDate);
            var sentAt = Clamp(start.AddDays(1).AddHours(2), start, now);
            foreach (var userId in eligible)
            {
                if (SeedHash.Of(userId, movie.MovieId, NoticeSalt) % 100 >= EarlierNoticePercent)
                    continue;
                if (existing.Add((userId, movie.MovieId)))
                    rows.Add(Notice(userId, movie.MovieId, sentAt));
            }
        }

        foreach (var movie in fresh)
        {
            var start = BusinessTime.StartOfDayUtc(movie.ReleaseDate);
            var sentAt = Clamp(start.AddHours(8), start, now.AddMinutes(-30));
            foreach (var userId in eligible.Take(FreshNoticeCustomers))
                if (existing.Add((userId, movie.MovieId)))
                    rows.Add(Notice(userId, movie.MovieId, sentAt));
        }

        if (rows.Count == 0)
            return 0;

        db.MovieIntroEmailNotices.AddRange(rows);
        await db.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    private static MovieIntroEmailNotice Notice(int userId, int movieId, DateTime sentAt) =>
        new()
        {
            UserId = userId,
            MovieId = movieId,
            SentAt = sentAt,
        };

    private static DateTime Clamp(DateTime value, DateTime min, DateTime max)
    {
        var capped = value > max ? max : value;
        return capped < min ? min : capped;
    }
}
