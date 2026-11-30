using Cinema.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class RoomRentalRateSeedGroup : ISeedGroup
{
    private const int IncludedAttendees = 20;
    private const decimal PriceStep = 10_000m;

    private sealed record BandSeed(
        string Label,
        TimeOnly Start,
        TimeOnly End,
        int MinDurationMinutes,
        int MaxDurationMinutes,
        decimal BasePrice,
        decimal PerPersonFee
    );

    private static readonly BandSeed[] Bands =
    [
        new("Khung sáng", new TimeOnly(8, 0), new TimeOnly(12, 0), 90, 240, 1_500_000m, 30_000m),
        new("Khung chiều", new TimeOnly(12, 0), new TimeOnly(17, 0), 90, 240, 1_800_000m, 35_000m),
        new("Khung tối", new TimeOnly(17, 0), new TimeOnly(23, 59), 90, 210, 2_500_000m, 45_000m),
    ];

    public string Name => "room-rental-rates";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;

        var rooms = await db
            .CinemaRooms.AsNoTracking()
            .Include(r => r.ScreenType)
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomId)
            .ToListAsync(cancellationToken);
        if (rooms.Count == 0)
            return;

        var existing = (
            await db
                .RoomRentalRates.IgnoreQueryFilters()
                .Select(r => new { r.RoomId, r.Name })
                .ToListAsync(cancellationToken)
        )
            .Select(r => (r.RoomId, r.Name))
            .ToHashSet();

        var now = DateTime.UtcNow;
        var created = new List<RoomRentalRate>();

        foreach (var room in rooms)
        {
            var multiplier = PriceMultiplier(room.ScreenType?.Name);
            foreach (var band in Bands)
            {
                var name = $"{band.Label} - {room.RoomName}";
                if (existing.Contains((room.RoomId, name)))
                    continue;

                created.Add(
                    new RoomRentalRate
                    {
                        Name = name,
                        RoomId = room.RoomId,
                        StartTime = band.Start,
                        EndTime = band.End,
                        MinDurationMinutes = band.MinDurationMinutes,
                        MaxDurationMinutes = band.MaxDurationMinutes,
                        BasePrice = Scale(band.BasePrice, multiplier),
                        PerPersonFee = Scale(band.PerPersonFee, multiplier, 1_000m),
                        IncludedAttendees = IncludedAttendees,
                        IsActive = true,
                        CreatedAt = now.AddDays(-90),
                    }
                );
            }
        }

        var first = rooms[0];
        var pausedName = $"Khung cuối tuần cao điểm - {first.RoomName}";
        if (!existing.Contains((first.RoomId, pausedName)))
            created.Add(
                new RoomRentalRate
                {
                    Name = pausedName,
                    RoomId = first.RoomId,
                    StartTime = new TimeOnly(17, 0),
                    EndTime = new TimeOnly(23, 59),
                    MinDurationMinutes = 240,
                    MaxDurationMinutes = 360,
                    BasePrice = 4_000_000m,
                    PerPersonFee = 60_000m,
                    IncludedAttendees = IncludedAttendees,
                    IsActive = false,
                    CreatedAt = now.AddDays(-60),
                    UpdatedAt = now.AddDays(-20),
                }
            );

        var deletedName = $"Gói sinh nhật (cũ) - {first.RoomName}";
        if (!existing.Contains((first.RoomId, deletedName)))
            created.Add(
                new RoomRentalRate
                {
                    Name = deletedName,
                    RoomId = first.RoomId,
                    StartTime = new TimeOnly(9, 0),
                    EndTime = new TimeOnly(21, 0),
                    MinDurationMinutes = 120,
                    MaxDurationMinutes = 180,
                    BasePrice = 1_200_000m,
                    PerPersonFee = 0m,
                    IncludedAttendees = 0,
                    IsActive = false,
                    IsDeleted = true,
                    DeletedAt = now.AddDays(-45),
                    CreatedAt = now.AddDays(-120),
                    UpdatedAt = now.AddDays(-45),
                }
            );

        if (created.Count == 0)
            return;

        db.RoomRentalRates.AddRange(created);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation("Seeded {Count} room rental rates.", created.Count);
    }

    private static decimal PriceMultiplier(string? screenType) =>
        screenType switch
        {
            RoomCatalogSeedGroup.ScreenTypeImax => 1.8m,
            RoomCatalogSeedGroup.ScreenType3D => 1.25m,
            _ => 1m,
        };

    private static decimal Scale(decimal value, decimal multiplier, decimal step = PriceStep) =>
        Math.Round(value * multiplier / step, 0, MidpointRounding.AwayFromZero) * step;
}
