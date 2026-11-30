using Cinema.Application.Services.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class RetentionStatSeedGroup : ISeedGroup
{
    public string Name => "retention-stats";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;

        await new RetentionStatsService(db).RefreshAsync(cancellationToken);
        db.ChangeTracker.Clear();

        context.Logger.LogInformation(
            "Retention stats seeded: {Count} cohort rows.",
            await db.CustomerRetentionStats.CountAsync(cancellationToken)
        );
    }
}
