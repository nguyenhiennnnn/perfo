using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ReviewSurveySeedGroup : ISeedGroup
{
    private const int ReviewPercent = 60;
    private const int SurveyPercent = 55;
    private const int ForcedSurveysPerDay = 2;
    private const int MinReviewDelayMinutes = 10;
    private const int ReviewDelaySpreadMinutes = 900;
    private const int MinSurveyDelayMinutes = 5;
    private const int SurveyDelaySpreadMinutes = 175;

    private static readonly string[][] Comments =
    [
        ["Nội dung nhạt, không như kỳ vọng sau khi xem quảng cáo."],
        ["Kịch bản còn nhiều chỗ dễ đoán, mình kỳ vọng nhiều hơn."],
        [
            "Phim tạm được, phù hợp xem giải trí cuối tuần.",
            "Có vài đoạn hay nhưng nhịp phim chưa thật sự lôi cuốn.",
        ],
        [
            "Phim ổn, nội dung hấp dẫn, chỉ hơi dài ở đoạn giữa.",
            "Hình ảnh đẹp, diễn viên diễn tốt, kết phim hơi vội.",
            "Đáng tiền vé, cả nhà đều thích.",
        ],
        [
            "Phim hay, hình ảnh và âm thanh tuyệt vời, rất đáng xem trên màn hình lớn.",
            "Cốt truyện cuốn hút, diễn xuất tốt, xem xong vẫn còn nhớ mãi.",
            "Phòng chiếu sạch sẽ, âm thanh sống động, sẽ quay lại ủng hộ.",
            "Một trong những phim hay nhất mình xem năm nay.",
        ],
    ];

    private static readonly int[][] NormalScores =
    [
        [5, 5, 5, 5],
        [5, 5, 4, 5],
        [4, 5, 5, 4],
        [4, 4, 4, 4],
        [5, 4, 4, 5],
        [4, 4, 5, 4],
        [5, 5, 5, 4],
        [4, 4, 4, 3],
        [5, 4, 5, 5],
        [4, 3, 5, 4],
    ];

    private static readonly int[] NormalCounter = [5, 4, 4, 5, 3, 4];

    private static readonly int[][] LowScores =
    [
        [2, 3, 2, 2],
        [3, 2, 2, 2],
        [2, 2, 1, 3],
        [1, 2, 2, 2],
        [2, 2, 2, 3],
        [2, 1, 3, 2],
    ];

    private static readonly int[] LowCounter = [2, 3, 3, 2, 4, 3];

    private sealed record Viewing(
        int LineId,
        int UserId,
        int OrderId,
        int MovieId,
        int ShowtimeId,
        int RoomId,
        DateTime EndTime,
        DateTime CheckedInAt,
        bool InviteOptIn
    );

    private sealed record Candidate(Viewing Viewing, DateTime CreatedAt, DateOnly Day);

    private sealed record SurveyPlan(Candidate Candidate, int[] Scores, int Counter);

    private sealed record RewardPlan(int UserId, int MovieId, DateTime At);

    private readonly record struct AlertRun(int RoomId, DateOnly End);

    public string Name => "reviews-surveys";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;
        var settings =
            await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
            ?? new CinemaSettings();

        var viewings = await LoadViewingsAsync(db, now, cancellationToken);
        if (viewings.Count == 0)
        {
            context.Logger.LogWarning(
                "Skip seeding reviews and surveys: no checked-in tickets of finished showtimes."
            );
            return;
        }

        var reviews = await SeedReviewsAsync(db, settings, viewings, now, cancellationToken);
        db.ChangeTracker.Clear();
        var surveys = await SeedSurveysAsync(db, settings, viewings, now, cancellationToken);

        context.Logger.LogInformation(
            "Reviews and surveys seeded: {Reviews} reviews, {Surveys} surveys.",
            reviews,
            surveys
        );
    }

    private static async Task<List<Viewing>> LoadViewingsAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .OrderLines.AsNoTracking()
            .Where(l =>
                l.LineType == OrderLineType.Ticket
                && l.IsCheckedIn
                && l.CheckedInAt != null
                && l.ShowtimeId != null
                && l.RefundedQuantity < l.Quantity
                && l.Order.Status == OrderStatus.Confirmed
                && l.Order.UserId != null
                && l.Order.User!.IsActive
                && l.Order.User.CustomerProfile != null
                && l.Showtime!.Status != ShowtimeStatus.Cancelled
                && l.Showtime.EndTime <= now
                && !db.OrderExchanges.Any(e => e.OldOrderLineId == l.OrderLineId)
            )
            .Select(l => new
            {
                l.OrderLineId,
                UserId = l.Order.UserId!.Value,
                l.OrderId,
                ShowtimeId = l.ShowtimeId!.Value,
                l.Showtime!.MovieId,
                l.Showtime.RoomId,
                l.Showtime.EndTime,
                CheckedInAt = l.CheckedInAt!.Value,
                InviteOptIn = l.Order.User!.CustomerProfile!.ReminderAndReviewInvites,
            })
            .ToListAsync(cancellationToken);

        return
        [
            .. rows.Select(r => new Viewing(
                r.OrderLineId,
                r.UserId,
                r.OrderId,
                r.MovieId,
                r.ShowtimeId,
                r.RoomId,
                r.EndTime,
                r.CheckedInAt,
                r.InviteOptIn
            )),
        ];
    }

    private static async Task<int> SeedReviewsAsync(
        AppDbContext db,
        CinemaSettings settings,
        List<Viewing> viewings,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var reviewed = (
            await db
                .Reviews.AsNoTracking()
                .Select(r => new { r.UserId, r.MovieId })
                .ToListAsync(cancellationToken)
        )
            .Select(r => (r.UserId, r.MovieId))
            .ToHashSet();
        var noticed = (
            await db
                .ReviewInviteNotices.AsNoTracking()
                .Select(n => new { n.UserId, n.MovieId })
                .ToListAsync(cancellationToken)
        )
            .Select(n => (n.UserId, n.MovieId))
            .ToHashSet();
        var rewarded = (
            await db
                .ReviewPointRewards.AsNoTracking()
                .Select(r => new { r.UserId, r.MovieId })
                .ToListAsync(cancellationToken)
        )
            .Select(r => (r.UserId, r.MovieId))
            .ToHashSet();

        var firstViewings = viewings
            .GroupBy(v => (v.UserId, v.MovieId))
            .Select(g => g.OrderBy(v => v.EndTime).ThenBy(v => v.LineId).First())
            .OrderBy(v => v.EndTime)
            .ThenBy(v => v.UserId)
            .ToList();

        var minHours = Math.Max(settings.ReviewInviteMinHours, 0);
        var spreadMinutes = Math.Max(settings.ReviewInviteMaxHours - minHours, 0) * 60;
        var rewardPoints = settings.ReviewRewardPoints;

        var newReviews = new List<Review>();
        var newNotices = new List<ReviewInviteNotice>();
        var rewardPlans = new List<RewardPlan>();

        foreach (var v in firstViewings)
        {
            var key = (v.UserId, v.MovieId);

            DateTime? inviteAt = null;
            if (v.InviteOptIn)
            {
                var at = v
                    .EndTime.AddHours(minHours)
                    .AddMinutes(SeedHash.Of(v.UserId, v.MovieId, 1) % (spreadMinutes + 1));
                if (at <= now)
                    inviteAt = at;
            }

            if (inviteAt is { } sentAt && noticed.Add(key))
                newNotices.Add(
                    new ReviewInviteNotice
                    {
                        UserId = v.UserId,
                        MovieId = v.MovieId,
                        ShowtimeId = v.ShowtimeId,
                        SentAt = sentAt,
                    }
                );

            if (reviewed.Contains(key) || SeedHash.Of(v.UserId, v.MovieId, 2) % 100 >= ReviewPercent)
                continue;

            var reviewAt = (inviteAt ?? v.EndTime.AddMinutes(30)).AddMinutes(
                MinReviewDelayMinutes + SeedHash.Of(v.UserId, v.MovieId, 4) % ReviewDelaySpreadMinutes
            );
            if (reviewAt > now)
                continue;

            var rating = RatingOf(SeedHash.Of(v.UserId, v.MovieId, 3));
            var commentHash = SeedHash.Of(v.UserId, v.MovieId, 5);
            var pool = Comments[rating - 1];
            newReviews.Add(
                new Review
                {
                    UserId = v.UserId,
                    MovieId = v.MovieId,
                    Rating = rating,
                    Comment = commentHash % 5 == 0 ? null : pool[commentHash % pool.Length],
                    IsVerifiedViewer = true,
                    CreatedAt = reviewAt,
                }
            );
            reviewed.Add(key);

            if (rewardPoints > 0 && !rewarded.Contains(key))
                rewardPlans.Add(new RewardPlan(v.UserId, v.MovieId, reviewAt));
        }

        if (newReviews.Count == 0 && newNotices.Count == 0 && rewardPlans.Count == 0)
            return 0;

        db.Reviews.AddRange(newReviews);
        db.ReviewInviteNotices.AddRange(newNotices);
        await AddRewardsAsync(db, settings, rewardPlans, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        await RefreshAverageRatingsAsync(
            db,
            newReviews.Select(r => r.MovieId).Distinct().ToList(),
            cancellationToken
        );
        return newReviews.Count;
    }

    private static async Task AddRewardsAsync(
        AppDbContext db,
        CinemaSettings settings,
        List<RewardPlan> plans,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        if (plans.Count == 0)
            return;

        var reward = settings.ReviewRewardPoints;
        var userIds = plans.Select(p => p.UserId).Distinct().ToList();
        var indebted = await db
            .CustomerProfiles.Where(p => userIds.Contains(p.UserId) && p.PointDebt > 0)
            .ToDictionaryAsync(p => p.UserId, cancellationToken);

        foreach (var plan in plans.OrderBy(p => p.At).ThenBy(p => p.UserId))
        {
            var offset = 0;
            if (indebted.TryGetValue(plan.UserId, out var profile) && profile.PointDebt > 0)
            {
                offset = Math.Min(profile.PointDebt, reward);
                profile.PointDebt -= offset;
            }

            var available = reward - offset;
            var expiresAt = plan.At.AddMonths(settings.PointsExpiryMonths);
            var expired = expiresAt <= now;
            var entry = new LoyaltyPointEntry
            {
                UserId = plan.UserId,
                Type = LoyaltyLotType.Bonus,
                Points = reward,
                RemainingPoints = expired ? 0 : available,
                EarnedAt = plan.At,
                ExpiresAt = expiresAt,
            };
            db.LoyaltyPointEntries.Add(entry);
            db.ReviewPointRewards.Add(
                new ReviewPointReward
                {
                    UserId = plan.UserId,
                    MovieId = plan.MovieId,
                    Points = reward,
                    GrantedAt = plan.At,
                }
            );
            db.LoyaltyPointTransactions.Add(
                Transaction(plan.UserId, entry, LoyaltyTransactionType.Bonus, reward, plan.At)
            );
            if (offset > 0)
                db.LoyaltyPointTransactions.Add(
                    Transaction(plan.UserId, entry, LoyaltyTransactionType.Revoke, -offset, plan.At)
                );
            if (expired && available > 0)
                db.LoyaltyPointTransactions.Add(
                    Transaction(
                        plan.UserId,
                        entry,
                        LoyaltyTransactionType.Expire,
                        -available,
                        expiresAt
                    )
                );
        }
    }

    private static LoyaltyPointTransaction Transaction(
        int userId,
        LoyaltyPointEntry entry,
        LoyaltyTransactionType type,
        int points,
        DateTime at
    ) =>
        new()
        {
            UserId = userId,
            Entry = entry,
            Type = type,
            Points = points,
            CreatedAt = at,
        };

    private static async Task RefreshAverageRatingsAsync(
        AppDbContext db,
        List<int> movieIds,
        CancellationToken cancellationToken
    )
    {
        if (movieIds.Count == 0)
            return;

        var ratings = await db
            .Reviews.AsNoTracking()
            .Where(r => movieIds.Contains(r.MovieId) && r.IsVerifiedViewer)
            .Select(r => new { r.MovieId, r.Rating })
            .ToListAsync(cancellationToken);

        foreach (var group in ratings.GroupBy(r => r.MovieId))
        {
            var movieId = group.Key;
            var average = Math.Round(
                (decimal)group.Average(r => r.Rating),
                2,
                MidpointRounding.AwayFromZero
            );
            await db
                .Movies.Where(m => m.MovieId == movieId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.AverageRating, average),
                    cancellationToken
                );
        }
    }

    private static async Task<int> SeedSurveysAsync(
        AppDbContext db,
        CinemaSettings settings,
        List<Viewing> viewings,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var opening = settings.OpeningTime;
        var closing = settings.ClosingTime;

        var existing = (
            await db
                .ExperienceSurveys.AsNoTracking()
                .Select(s => new { s.UserId, s.ShowtimeId })
                .ToListAsync(cancellationToken)
        )
            .Select(s => (s.UserId, s.ShowtimeId))
            .ToHashSet();
        var fresh = existing.Count == 0 && !await db.RoomQualityAlerts.AnyAsync(cancellationToken);

        var candidates = viewings
            .GroupBy(v => (v.UserId, v.ShowtimeId))
            .Select(g => g.OrderBy(v => v.CheckedInAt).ThenBy(v => v.LineId).First())
            .Select(v => new
            {
                Viewing = v,
                At = v.EndTime.AddMinutes(
                    MinSurveyDelayMinutes
                        + SeedHash.Of(v.UserId, v.ShowtimeId, 11) % (SurveyDelaySpreadMinutes + 1)
                ),
            })
            .Where(x => x.At <= now)
            .Select(x => new Candidate(x.Viewing, x.At, BusinessDay.Of(x.At, opening, closing)))
            .ToList();

        var span = Math.Max(settings.RoomQualityAlertDays, 1);
        var today = BusinessDay.Of(now, opening, closing);
        AlertRun? active = null;
        AlertRun? resolved = null;
        if (fresh)
        {
            var activeRooms = (
                await db
                    .CinemaRooms.AsNoTracking()
                    .Where(r => r.IsActive)
                    .Select(r => r.RoomId)
                    .ToListAsync(cancellationToken)
            ).ToHashSet();
            var daysByRoom = candidates
                .Where(c => activeRooms.Contains(c.Viewing.RoomId))
                .GroupBy(c => c.Viewing.RoomId)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.Select(c => c.Day).ToHashSet());
            active = FindActiveRun(daysByRoom, today, span);
            resolved = FindResolvedRun(daysByRoom, active?.RoomId, today, span);
        }

        var lowDays = new HashSet<(int RoomId, DateOnly Day)>();
        foreach (var run in new[] { active, resolved }.OfType<AlertRun>())
            for (var i = 0; i < span; i++)
                lowDays.Add((run.RoomId, run.End.AddDays(-i)));

        var plans = new List<SurveyPlan>();
        foreach (var group in candidates.GroupBy(c => (c.Viewing.RoomId, c.Day)))
        {
            var low = lowDays.Contains(group.Key);
            var ordered = group
                .OrderBy(c => SeedHash.Of(c.Viewing.UserId, c.Viewing.ShowtimeId, 12))
                .ThenBy(c => c.Viewing.UserId)
                .ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var c = ordered[i];
                var key = (c.Viewing.UserId, c.Viewing.ShowtimeId);
                if (existing.Contains(key))
                    continue;

                var forced = low && i < ForcedSurveysPerDay;
                if (!forced && SeedHash.Of(key.UserId, key.ShowtimeId, 13) % 100 >= SurveyPercent)
                    continue;

                var pick = SeedHash.Of(key.UserId, key.ShowtimeId, 14);
                var scores = low ? LowScores : NormalScores;
                var counters = low ? LowCounter : NormalCounter;
                plans.Add(
                    new SurveyPlan(
                        c,
                        scores[pick % scores.Length],
                        counters[SeedHash.Of(key.UserId, key.ShowtimeId, 15) % counters.Length]
                    )
                );
            }
        }

        if (plans.Count == 0)
            return 0;

        db.ExperienceSurveys.AddRange(
            plans.Select(p => new ExperienceSurvey
            {
                UserId = p.Candidate.Viewing.UserId,
                ShowtimeId = p.Candidate.Viewing.ShowtimeId,
                OrderId = p.Candidate.Viewing.OrderId,
                RoomRating = p.Scores[0],
                SoundRating = p.Scores[1],
                PictureRating = p.Scores[2],
                CleanlinessRating = p.Scores[3],
                CounterServiceRating = p.Counter,
                CreatedAt = p.Candidate.CreatedAt,
            })
        );

        if (active is { } activeRun)
            AddAlert(db, settings, plans, activeRun, span, now, false);
        if (resolved is { } resolvedRun)
            AddAlert(db, settings, plans, resolvedRun, span, now, true);

        await db.SaveChangesAsync(cancellationToken);
        return plans.Count;
    }

    private static AlertRun? FindActiveRun(
        Dictionary<int, HashSet<DateOnly>> daysByRoom,
        DateOnly today,
        int span
    )
    {
        foreach (var (roomId, days) in daysByRoom)
        {
            var end = days.Contains(today) ? today : today.AddDays(-1);
            if (Covers(days, end, span))
                return new AlertRun(roomId, end);
        }

        return null;
    }

    private static AlertRun? FindResolvedRun(
        Dictionary<int, HashSet<DateOnly>> daysByRoom,
        int? excludedRoomId,
        DateOnly today,
        int span
    )
    {
        AlertRun? best = null;
        var latestAllowed = today.AddDays(-span - 1);
        foreach (var (roomId, days) in daysByRoom)
        {
            if (roomId == excludedRoomId)
                continue;

            foreach (var end in days.Where(d => d <= latestAllowed && Covers(days, d, span)))
                if (best is null || end > best.Value.End)
                    best = new AlertRun(roomId, end);
        }

        return best;
    }

    private static bool Covers(HashSet<DateOnly> days, DateOnly end, int span) =>
        Enumerable.Range(0, span).All(i => days.Contains(end.AddDays(-i)));

    private static void AddAlert(
        AppDbContext db,
        CinemaSettings settings,
        List<SurveyPlan> plans,
        AlertRun run,
        int span,
        DateTime now,
        bool resolved
    )
    {
        var from = run.End.AddDays(-(span - 1));
        var inRun = plans
            .Where(p =>
                p.Candidate.Viewing.RoomId == run.RoomId
                && p.Candidate.Day >= from
                && p.Candidate.Day <= run.End
            )
            .ToList();
        if (inRun.Count == 0)
            return;

        var average = Math.Round(
            inRun.Sum(p => p.Scores.Sum() / 4m) / inRun.Count,
            2,
            MidpointRounding.AwayFromZero
        );
        var detectedAt = Min(now, inRun.Max(p => p.Candidate.CreatedAt).AddMinutes(10));
        db.RoomQualityAlerts.Add(
            new RoomQualityAlert
            {
                RoomId = run.RoomId,
                FromDate = from,
                ToDate = run.End,
                ConsecutiveDays = span,
                AverageScore = average,
                Threshold = settings.RoomQualityAlertThreshold,
                DetectedAt = detectedAt,
                NotifiedAt = Min(now, detectedAt.AddMinutes(2)),
                ResolvedAt = resolved ? Min(now, detectedAt.AddHours(30)) : null,
            }
        );
    }

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;

    private static int RatingOf(int hash) =>
        (hash % 100) switch
        {
            < 40 => 5,
            < 75 => 4,
            < 90 => 3,
            < 97 => 2,
            _ => 1,
        };
}
