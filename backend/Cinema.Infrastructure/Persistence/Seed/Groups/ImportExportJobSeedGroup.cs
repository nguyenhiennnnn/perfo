using System.Security.Cryptography;
using System.Text;
using Cinema.Application.Services.ImportExport;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ImportExportJobSeedGroup : ISeedGroup
{
    private const int ExportRetentionHours = 24;

    private enum Who
    {
        Admin,
        Manager,
        ShiftLead,
        Employee,
    }

    private sealed record JobSpec(
        string Key,
        ImportExportJobType Type,
        string Module,
        string Format,
        ImportExportJobStatus Status,
        Who Actor,
        int DaysAgo,
        int Rows,
        int Failed = 0,
        int Progress = 100,
        string? Error = null,
        object? Parameters = null,
        string? FileName = null,
        int AgeMinutes = 0,
        bool Background = false
    );

    private static readonly string[] IpAddresses =
    [
        "113.161.72.14",
        "27.72.98.205",
        "14.231.180.66",
        "171.250.33.9",
    ];

    private static readonly string[] UserAgents =
    [
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:127.0) Gecko/20100101 Firefox/127.0",
    ];

    public string Name => "import-export-jobs";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var actors = await LoadActorsAsync(db, cancellationToken);
        if (!actors.ContainsKey(Who.Admin))
            return;

        var specs = BuildSpecs();
        var ids = specs.Select(s => IdOf(s.Key)).ToList();
        var existing = await db
            .ImportExportJobs.AsNoTracking()
            .Where(j => ids.Contains(j.JobId))
            .Select(j => j.JobId)
            .ToListAsync(cancellationToken);
        var taken = existing.ToHashSet();

        var now = DateTime.UtcNow;
        var jobs = new List<ImportExportJob>();
        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (taken.Contains(ids[i]))
                continue;

            var actorId = actors.GetValueOrDefault(spec.Actor, actors[Who.Admin]);
            jobs.Add(Build(spec, ids[i], i, actorId, now));
        }

        if (jobs.Count == 0)
            return;

        db.ImportExportJobs.AddRange(jobs.OrderBy(j => j.CreatedAt));
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Count} import/export jobs (types {Types}, statuses {Statuses}, modules {Modules}).",
            jobs.Count,
            jobs.Select(j => j.Type).Distinct().Count(),
            jobs.Select(j => j.Status).Distinct().Count(),
            jobs.Select(j => j.Module).Distinct().Count()
        );
    }

    private static ImportExportJob Build(JobSpec spec, Guid jobId, int index, int actorId, DateTime now)
    {
        var createdAt = spec.AgeMinutes > 0
            ? now.AddMinutes(-spec.AgeMinutes)
            : now.Date
                .AddDays(-spec.DaysAgo)
                .AddHours(1 + SeedHash.Of(index, 1, 51) % 14)
                .AddMinutes(SeedHash.Of(index, 2, 51) % 60);
        if (createdAt > now.AddMinutes(-1))
            createdAt = createdAt.AddDays(-1);

        var role = spec.Actor == Who.Admin ? Roles.Admin : Roles.Employee;
        var job = new ImportExportJob
        {
            JobId = jobId,
            Type = spec.Type,
            Module = spec.Module,
            Format = spec.Format,
            Status = spec.Status,
            CreatedByUserId = actorId,
            ActorRole = role,
            IpAddress = IpAddresses[SeedHash.Of(index, 3, 51) % IpAddresses.Length],
            UserAgent = UserAgents[SeedHash.Of(index, 4, 51) % UserAgents.Length],
            Parameters = spec.Parameters is null ? null : ImportExportJson.Serialize(spec.Parameters),
            IsSensitive = ImportExportModules.IsSensitive(spec.Module),
            IsPiiMasked =
                spec.Type == ImportExportJobType.Export
                && role != Roles.Admin
                && ImportExportModules.ContainsPersonalData(spec.Module),
            CreatedAt = createdAt,
            FileName = spec.FileName
                ?? (
                    spec.Type == ImportExportJobType.Export
                        ? $"{spec.Module}-{createdAt:yyyyMMdd-HHmmss}.{spec.Format}"
                        : null
                ),
            TotalRows = spec.Rows,
        };

        var startedAt = createdAt.AddSeconds(1 + SeedHash.Of(index, 5, 51) % 4);
        var seconds = spec.Type == ImportExportJobType.Rebuild
            ? Math.Max(5, spec.Rows * 4)
            : 2 + spec.Rows / 300 + SeedHash.Of(index, 6, 51) % 3;

        switch (spec.Status)
        {
            case ImportExportJobStatus.Queued:
                job.Progress = 0;
                break;
            case ImportExportJobStatus.Running:
                job.Progress = spec.Progress;
                job.StartedAt = startedAt;
                break;
            case ImportExportJobStatus.Completed:
                job.Progress = 100;
                job.StartedAt = startedAt;
                job.CompletedAt = startedAt.AddSeconds(seconds);
                job.SuccessRows = spec.Rows - spec.Failed;
                job.FailedRows = spec.Failed;
                break;
            default:
                job.Progress = spec.Progress;
                job.StartedAt = startedAt;
                job.CompletedAt = startedAt.AddSeconds(seconds);
                job.ErrorMessage = spec.Error;
                if (spec.Type == ImportExportJobType.Import)
                    job.FailedRows = spec.Rows;
                break;
        }

        if (spec.Type != ImportExportJobType.Rebuild)
            job.FileSizeBytes = FileSize(spec, index);

        if (
            spec.Type == ImportExportJobType.Export
            && spec.Status == ImportExportJobStatus.Completed
            && spec.Background
            && job.CompletedAt is { } completedAt
            && completedAt.AddHours(ExportRetentionHours) <= now
        )
            job.ExpiresAt = completedAt.AddHours(ExportRetentionHours);

        return job;
    }

    private static long? FileSize(JobSpec spec, int index)
    {
        if (spec.Status is ImportExportJobStatus.Failed && spec.Type == ImportExportJobType.Export)
            return null;

        var jitter = SeedHash.Of(index, 7, 51) % 2_000;
        if (spec.Type == ImportExportJobType.Import)
            return 4_000L + spec.Rows * 110L + jitter;

        return spec.Format switch
        {
            "pdf" => 60_000L + spec.Rows * 900L + jitter,
            "csv" => 400L + spec.Rows * 140L + jitter,
            _ => 6_000L + spec.Rows * 95L + jitter,
        };
    }

    private static Guid IdOf(string key) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"perfo-seed-import-export-job:{key}")));

    private static List<JobSpec> BuildSpecs()
    {
        const ImportExportJobType export = ImportExportJobType.Export;
        const ImportExportJobType import = ImportExportJobType.Import;
        const ImportExportJobType rebuild = ImportExportJobType.Rebuild;
        const ImportExportJobStatus done = ImportExportJobStatus.Completed;
        const ImportExportJobStatus failed = ImportExportJobStatus.Failed;

        var now = DateTime.UtcNow;

        object Window(int fromDaysAgo, int toDaysAgo) =>
            new
            {
                FromDate = now.AddDays(-fromDaysAgo).ToString("yyyy-MM-dd"),
                ToDate = now.AddDays(-toDaysAgo).ToString("yyyy-MM-dd"),
            };

        return
        [
            new("export-movies", export, ImportExportModules.Movies, "csv", done, Who.Admin, 2, 48),
            new("export-showtimes", export, ImportExportModules.Showtimes, "xlsx", done, Who.Admin, 3, 312, Parameters: Window(10, 3)),
            new("export-orders-admin", export, ImportExportModules.Orders, "xlsx", done, Who.Admin, 1, 1840, Parameters: Window(30, 1), Background: true),
            new("export-orders-employee", export, ImportExportModules.Orders, "csv", done, Who.Employee, 4, 220, Parameters: Window(7, 4)),
            new("export-payments", export, ImportExportModules.Payments, "xlsx", done, Who.Admin, 5, 2100, Parameters: Window(30, 5), Background: true),
            new("export-redemptions", export, ImportExportModules.PromotionRedemptions, "xlsx", done, Who.Manager, 6, 95, Parameters: Window(30, 6)),
            new("export-users", export, ImportExportModules.Users, "xlsx", done, Who.Admin, 9, 260),
            new("export-seat-layout", export, ImportExportModules.SeatLayout, "xlsx", done, Who.Admin, 12, 150),
            new("export-revenue", export, ImportExportModules.RevenueReport, "pdf", done, Who.Admin, 1, 30, Parameters: Window(30, 1)),
            new("export-top-movies", export, ImportExportModules.TopMoviesReport, "pdf", done, Who.Admin, 7, 10, Parameters: Window(30, 7)),
            new("export-employee-performance", export, ImportExportModules.EmployeePerformanceReport, "xlsx", done, Who.Admin, 8, 12, Parameters: Window(30, 8)),
            new("export-finance", export, ImportExportModules.FinanceReport, "pdf", done, Who.Admin, 14, 45, Parameters: Window(45, 14)),
            new("export-reconciliation", export, ImportExportModules.Reconciliation, "xlsx", done, Who.Admin, 16, 380, Parameters: Window(30, 16)),
            new("export-orders-old", export, ImportExportModules.Orders, "xlsx", done, Who.Admin, 33, 4200, Parameters: Window(60, 33), Background: true),
            new("export-payments-shiftlead", export, ImportExportModules.Payments, "csv", done, Who.ShiftLead, 21, 640, Parameters: Window(28, 21)),
            new("export-showtimes-old", export, ImportExportModules.Showtimes, "csv", done, Who.Manager, 27, 540, Parameters: Window(60, 27), Background: true),
            new("export-orders-failed", export, ImportExportModules.Orders, "xlsx", failed, Who.Admin, 11, 3100, Progress: 62, Error: Messages.Job_UnknownError, Parameters: Window(40, 11)),
            new("export-users-stale", export, ImportExportModules.Users, "csv", failed, Who.Admin, 19, 900, Progress: 35, Error: Messages.Job_StaleTimeout),
            new("export-orders-queued", export, ImportExportModules.Orders, "csv", ImportExportJobStatus.Queued, Who.Manager, 0, 1250, Parameters: Window(14, 0), AgeMinutes: 9),
            new("import-movies", import, ImportExportModules.Movies, "xlsx", done, Who.Admin, 13, 24, FileName: "phim-moi-thang-11.xlsx"),
            new("import-gift-cards", import, ImportExportModules.GiftCardBulk, "csv", done, Who.Admin, 10, 124, Failed: 6, FileName: "the-qua-tang-doanh-nghiep.csv"),
            new("import-showtimes", import, ImportExportModules.Showtimes, "xlsx", done, Who.Admin, 17, 63, Failed: 3, FileName: "lich-chieu-tuan-47.xlsx"),
            new("import-seat-layout", import, ImportExportModules.SeatLayout, "xlsx", done, Who.Admin, 22, 150, FileName: "so-do-ghe-phong-5.xlsx"),
            new("import-reconciliation", import, ImportExportModules.Reconciliation, "csv", done, Who.Admin, 6, 212, FileName: "sao-ke-ngan-hang-tuan-46.csv"),
            new("import-movies-failed", import, ImportExportModules.Movies, "xlsx", failed, Who.Admin, 15, 12, Error: "Tệp không có dòng dữ liệu hợp lệ nào, vui lòng kiểm tra lại định dạng cột.", FileName: "phim-loi-dinh-dang.xlsx"),
            new("import-gift-cards-failed", import, ImportExportModules.GiftCardBulk, "csv", failed, Who.Admin, 30, 40, Error: "Tệp không có dòng dữ liệu hợp lệ nào, vui lòng kiểm tra lại định dạng cột.", FileName: "the-qua-tang-thu-nghiem.csv"),
            new("import-showtimes-running", import, ImportExportModules.Showtimes, "xlsx", ImportExportJobStatus.Running, Who.Admin, 0, 400, Progress: 45, FileName: "lich-chieu-thang-12.xlsx", AgeMinutes: 20),
            new("rebuild-sales-stats-recent", rebuild, ImportExportModules.SalesStatsRebuild, "db", done, Who.Admin, 3, 14, Parameters: new { From = now.AddDays(-16).ToString("yyyy-MM-dd"), To = now.AddDays(-3).ToString("yyyy-MM-dd") }),
            new("rebuild-sales-stats-month", rebuild, ImportExportModules.SalesStatsRebuild, "db", done, Who.Admin, 26, 30, Parameters: new { From = now.AddDays(-55).ToString("yyyy-MM-dd"), To = now.AddDays(-26).ToString("yyyy-MM-dd") }),
            new("rebuild-stripe", rebuild, ImportExportModules.ReconciliationStripe, "db", done, Who.Admin, 8, 7, Parameters: new { From = now.AddDays(-14).ToString("yyyy-MM-dd"), To = now.AddDays(-8).ToString("yyyy-MM-dd") }),
            new("rebuild-stripe-failed", rebuild, ImportExportModules.ReconciliationStripe, "db", failed, Who.Admin, 18, 10, Progress: 40, Error: Messages.Job_UnknownError, Parameters: new { From = now.AddDays(-28).ToString("yyyy-MM-dd"), To = now.AddDays(-18).ToString("yyyy-MM-dd") }),
        ];
    }

    private static async Task<Dictionary<Who, int>> LoadActorsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var emails = new[]
        {
            SeedEmails.Admin,
            SeedEmails.Manager,
            SeedEmails.ShiftLead,
            SeedEmails.Employee,
        };
        var users = await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email))
            .Select(u => new { u.Email, u.UserId })
            .ToListAsync(cancellationToken);

        var map = new Dictionary<Who, int>();
        void Put(Who who, string email)
        {
            var user = users.FirstOrDefault(u => u.Email == email);
            if (user is not null)
                map[who] = user.UserId;
        }

        Put(Who.Admin, SeedEmails.Admin);
        Put(Who.Manager, SeedEmails.Manager);
        Put(Who.ShiftLead, SeedEmails.ShiftLead);
        Put(Who.Employee, SeedEmails.Employee);
        return map;
    }
}
