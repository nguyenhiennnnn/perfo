using Cinema.Application.Services.Segments;
using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class CustomerSegmentSeedGroup : ISeedGroup
{
    private const string GenreAction = "Hành động";
    private const string ScreenTypeImax = "IMAX";

    private sealed record SegmentSeed(
        string Name,
        string Description,
        SegmentConditionNode Condition,
        int CreatedDaysAgo,
        bool IsActive = true,
        bool IsDeleted = false
    );

    public string Name => "customer-segments";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;

        var genreIds = await db
            .Genres.AsNoTracking()
            .ToDictionaryAsync(g => g.Name, g => g.GenreId, cancellationToken);
        var screenTypeIds = await db
            .ScreenTypes.AsNoTracking()
            .ToDictionaryAsync(s => s.Name, s => s.ScreenTypeId, cancellationToken);

        var existing = (
            await db
                .CustomerSegments.IgnoreQueryFilters()
                .AsNoTracking()
                .Select(s => new { s.Name, s.IsDeleted })
                .ToListAsync(cancellationToken)
        )
            .Select(s => (s.Name, s.IsDeleted))
            .ToHashSet();

        var added = 0;
        foreach (var seed in Build(genreIds, screenTypeIds))
        {
            if (existing.Contains((seed.Name, seed.IsDeleted)))
                continue;

            if (SegmentConditionCompiler.Validate(seed.Condition) != SegmentConditionIssue.None)
            {
                context.Logger.LogWarning(
                    "Skip seeding segment {Name}: invalid condition.",
                    seed.Name
                );
                continue;
            }

            var createdAt = now.AddDays(-seed.CreatedDaysAgo);
            db.CustomerSegments.Add(
                new CustomerSegment
                {
                    Name = seed.Name,
                    Description = seed.Description,
                    ConditionJson = SegmentConditionCompiler.Serialize(seed.Condition),
                    IsActive = seed.IsActive,
                    IsDeleted = seed.IsDeleted,
                    DeletedAt = seed.IsDeleted ? createdAt.AddDays(10) : null,
                    CreatedAt = createdAt,
                    UpdatedAt = seed.IsActive && !seed.IsDeleted ? null : createdAt.AddDays(10),
                }
            );
            added++;
        }

        if (added > 0)
            await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        await new CustomerSegmentService(db).RefreshAsync(cancellationToken);
        db.ChangeTracker.Clear();

        context.Logger.LogInformation(
            "Customer segments seeded: {Added} new segments, {Profiles} segment profiles.",
            added,
            await db.CustomerSegmentProfiles.CountAsync(cancellationToken)
        );
    }

    private static List<SegmentSeed> Build(
        IReadOnlyDictionary<string, int> genreIds,
        IReadOnlyDictionary<string, int> screenTypeIds
    )
    {
        var seeds = new List<SegmentSeed>
        {
            new(
                "Khách thân thiết chi tiêu cao",
                "Khách đặt vé đều đặn và nằm nhóm chi tiêu cao trong kỳ xét.",
                And(Cond("activityStage", "eq", "Regular"), Cond("isHighSpender", "eq", "true")),
                120
            ),
            new(
                "Khách mới cần chăm sóc",
                "Khách mới tham gia, chưa quay lại quá một lần.",
                And(Cond("activityStage", "eq", "New"), Cond("lookbackOrderCount", "lte", "1")),
                100
            ),
            new(
                "Khách lâu chưa quay lại",
                "Khách đã ngừng đặt vé quá ngưỡng không hoạt động nhưng từng chi tiêu.",
                And(Cond("activityStage", "eq", "Lapsed"), Cond("totalSpent", "gte", "200000")),
                90
            ),
            new(
                "Khách giá trị cao có nguy cơ rời bỏ",
                "Khách có giá trị vòng đời cao nhưng đã lâu không đặt vé.",
                And(
                    Or(Cond("activityStage", "eq", "Lapsed"), Cond("daysSinceLastOrder", "gte", "45")),
                    Cond("estimatedLifetimeValue", "gte", "500000")
                ),
                80
            ),
            new(
                "Khách sắp lên hạng thành viên",
                "Khách còn ít điểm nữa là đạt hạng kế tiếp.",
                And(Cond("isNearTierUpgrade", "eq", "true")),
                70
            ),
            new(
                "Khách có điểm sắp hết hạn",
                "Khách đang có điểm thưởng sắp hết hạn trong thời gian nhắc.",
                And(Cond("expiringPoints", "gt", "0")),
                60
            ),
            new(
                "Khách đặt vé thường xuyên, mới gần đây",
                "Khách tần suất cao và vừa đặt vé gần đây.",
                And(Cond("isHighFrequency", "eq", "true"), Cond("recencyScore", "gte", "3")),
                50,
                IsActive: false
            ),
            new(
                "Phân khúc thử nghiệm cũ",
                "Phân khúc đã xóa, giữ lại để đối chiếu chiến dịch cũ.",
                And(Cond("lookbackOrderCount", "gte", "5")),
                150,
                IsDeleted: true
            ),
        };

        if (genreIds.TryGetValue(GenreAction, out var genreId))
            seeds.Add(
                new(
                    "Khách mê phim hành động",
                    "Khách có thể loại ưa thích là hành động.",
                    And(Cond("preferredGenreId", "eq", genreId.ToString())),
                    40
                )
            );

        if (screenTypeIds.TryGetValue(ScreenTypeImax, out var screenTypeId))
            seeds.Add(
                new(
                    "Khách ưa phòng IMAX",
                    "Khách có định dạng phòng ưa thích là IMAX.",
                    And(Cond("preferredScreenTypeId", "eq", screenTypeId.ToString())),
                    30
                )
            );

        return seeds;
    }

    private static SegmentConditionNode And(params SegmentConditionNode[] items) =>
        new() { Operator = "and", Items = [.. items] };

    private static SegmentConditionNode Or(params SegmentConditionNode[] items) =>
        new() { Operator = "or", Items = [.. items] };

    private static SegmentConditionNode Cond(string field, string op, string value) =>
        new()
        {
            Field = field,
            Op = op,
            Value = value,
        };
}
