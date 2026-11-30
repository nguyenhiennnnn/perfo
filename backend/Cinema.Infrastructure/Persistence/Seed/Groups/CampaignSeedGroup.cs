using Cinema.Application.Services.Campaigns;
using Cinema.Application.Services.Segments;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class CampaignSeedGroup : ISeedGroup
{
    private const string RetryError = "SmtpException: Mailbox temporarily unavailable";
    private const string ExhaustedError = "SmtpException: Recipient address rejected";
    private const string SkipNoConsent = "NoConsent";
    private const string SkipInactiveUser = "InactiveUser";
    private const int MaxAttempts = 3;

    private enum Kind
    {
        Sent,
        Opened,
        Pending,
        Retry,
        Exhausted,
        SkippedConsent,
        SkippedInactive,
    }

    private sealed record CustomerRow(int UserId, bool IsActive, bool Consent, bool HasEmail);

    private sealed record CampaignSeed(
        string Name,
        string SegmentName,
        CampaignChannel Channel,
        string Subject,
        string Body,
        CampaignStatus Status,
        int? ScheduledOffsetMinutes,
        PromotionDiscountType? PromoType,
        decimal? PromoValue,
        decimal? PromoMax,
        int? PromoDays,
        Kind[] Recipients,
        bool IsDeleted = false
    );

    private static readonly CampaignSeed[] Seeds =
    [
        new(
            "Chào mừng khách mới",
            "Khách mới cần chăm sóc",
            CampaignChannel.Email,
            "Quà chào mừng dành cho bạn",
            "Cảm ơn bạn đã tham gia. Dùng mã ưu đãi riêng cho lần đặt vé tiếp theo.",
            CampaignStatus.Draft,
            null,
            PromotionDiscountType.Percent,
            10m,
            50_000m,
            14,
            []
        ),
        new(
            "Ưu đãi cuối năm cho khách thân thiết",
            "Khách thân thiết chi tiêu cao",
            CampaignChannel.Email,
            "Ưu đãi cuối năm dành riêng cho bạn",
            "Tri ân khách thân thiết, nhận ưu đãi đặc biệt khi xem phim cuối năm.",
            CampaignStatus.Scheduled,
            3 * 24 * 60,
            PromotionDiscountType.FixedAmount,
            40_000m,
            null,
            30,
            []
        ),
        new(
            "Nhắc điểm sắp hết hạn",
            "Khách có điểm sắp hết hạn",
            CampaignChannel.Email,
            "Điểm thưởng của bạn sắp hết hạn",
            "Bạn có điểm thưởng sắp hết hạn. Đổi quà hoặc dùng điểm trước khi quá hạn.",
            CampaignStatus.Sending,
            -30,
            null,
            null,
            null,
            null,
            [
                Kind.Sent,
                Kind.Opened,
                Kind.Sent,
                Kind.Retry,
                Kind.Pending,
                Kind.Pending,
                Kind.Pending,
                Kind.SkippedConsent,
            ]
        ),
        new(
            "Kéo khách quay lại xem phim",
            "Khách lâu chưa quay lại",
            CampaignChannel.Email,
            "Lâu rồi chưa gặp, quay lại xem phim cùng ưu đãi",
            "Chúng tôi dành tặng bạn mã giảm giá cho lần quay lại rạp.",
            CampaignStatus.Completed,
            -10 * 24 * 60,
            PromotionDiscountType.FixedAmount,
            30_000m,
            null,
            30,
            [
                Kind.Opened,
                Kind.Sent,
                Kind.Opened,
                Kind.Sent,
                Kind.Sent,
                Kind.Exhausted,
                Kind.SkippedConsent,
                Kind.SkippedInactive,
            ]
        ),
        new(
            "Thông báo trong ứng dụng cho khách giá trị cao",
            "Khách giá trị cao có nguy cơ rời bỏ",
            CampaignChannel.InApp,
            "Ưu đãi giữ chân dành cho bạn",
            "Mở ứng dụng để xem ưu đãi dành riêng cho bạn trong tháng này.",
            CampaignStatus.Completed,
            -25 * 24 * 60,
            PromotionDiscountType.Percent,
            15m,
            80_000m,
            21,
            [Kind.Sent, Kind.Sent, Kind.Sent, Kind.Exhausted, Kind.SkippedConsent]
        ),
        new(
            "Chiến dịch thử nghiệm đã xóa",
            "Khách mới cần chăm sóc",
            CampaignChannel.Email,
            "Thử nghiệm",
            "Nội dung thử nghiệm của chiến dịch đã xóa.",
            CampaignStatus.Draft,
            null,
            null,
            null,
            null,
            null,
            [],
            true
        ),
    ];

    public string Name => "campaigns";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;

        var segments = await db.CustomerSegments.AsNoTracking().ToListAsync(cancellationToken);
        if (segments.Count == 0)
        {
            context.Logger.LogWarning("Skip seeding campaigns: no customer segments.");
            return;
        }

        var customers = await db
            .Users.AsNoTracking()
            .Where(u => u.Role.RoleName == Roles.Customer)
            .OrderBy(u => u.UserId)
            .Select(u => new CustomerRow(
                u.UserId,
                u.IsActive,
                u.CustomerProfile != null && u.CustomerProfile.MarketingOptIn,
                u.Email != null && u.Email != ""
            ))
            .ToListAsync(cancellationToken);

        var existing = (
            await db
                .Campaigns.IgnoreQueryFilters()
                .AsNoTracking()
                .Select(c => c.Name)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        var addedCampaigns = 0;
        foreach (var seed in Seeds)
        {
            if (existing.Contains(seed.Name))
                continue;

            var segment =
                segments.FirstOrDefault(s => s.Name == seed.SegmentName)
                ?? segments.FirstOrDefault(s => s.IsActive)
                ?? segments[0];
            var audience = await LoadAudienceAsync(db, segment, cancellationToken);

            db.Campaigns.Add(
                BuildCampaign(
                    seed,
                    Array.IndexOf(Seeds, seed),
                    segment.SegmentId,
                    customers,
                    audience,
                    now
                )
            );
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            addedCampaigns++;
        }

        context.Logger.LogInformation(
            "Campaigns seeded: {Campaigns} new campaigns, {Recipients} recipients in total.",
            addedCampaigns,
            await db.CampaignRecipients.CountAsync(cancellationToken)
        );
    }

    private static async Task<List<int>> LoadAudienceAsync(
        AppDbContext db,
        CustomerSegment segment,
        CancellationToken cancellationToken
    )
    {
        var condition = SegmentConditionCompiler.Deserialize(segment.ConditionJson);
        return await db
            .CustomerSegmentProfiles.AsNoTracking()
            .Where(SegmentConditionCompiler.Compile(condition))
            .OrderBy(p => p.UserId)
            .Select(p => p.UserId)
            .ToListAsync(cancellationToken);
    }

    private static Campaign BuildCampaign(
        CampaignSeed seed,
        int seedIndex,
        int segmentId,
        List<CustomerRow> customers,
        List<int> audience,
        DateTime now
    )
    {
        var scheduledAt = seed.ScheduledOffsetMinutes is { } offset
            ? now.AddMinutes(offset)
            : (DateTime?)null;
        var started = seed.Status is CampaignStatus.Sending or CampaignStatus.Completed;
        var preparedAt = started ? Min(scheduledAt!.Value.AddMinutes(1), now) : (DateTime?)null;
        var createdAt = (scheduledAt ?? now).AddDays(-3);

        var campaign = new Campaign
        {
            Name = seed.Name,
            SegmentId = segmentId,
            Channel = seed.Channel,
            Subject = seed.Subject,
            Body = seed.Body,
            PromoDiscountType = seed.PromoType,
            PromoDiscountValue = seed.PromoValue,
            PromoMaxDiscountAmount = seed.PromoMax,
            PromoValidityDays = seed.PromoDays,
            ScheduledAt = scheduledAt,
            Status = seed.Status,
            RecipientsPreparedAt = preparedAt,
            IsDeleted = seed.IsDeleted,
            DeletedAt = seed.IsDeleted ? Min(createdAt.AddDays(1), now) : null,
            CreatedAt = createdAt,
            UpdatedAt = seed.Status == CampaignStatus.Draft ? null : createdAt.AddDays(1),
        };

        if (preparedAt is not { } prepared)
            return campaign;

        var audienceSet = audience.ToHashSet();
        var good = customers
            .Where(c => c.IsActive && c.Consent && c.HasEmail)
            .OrderByDescending(c => audienceSet.Contains(c.UserId))
            .ThenBy(c => c.UserId)
            .Select(c => c.UserId)
            .ToList();
        var noConsent = customers
            .Where(c => c.IsActive && !c.Consent)
            .Select(c => c.UserId)
            .ToList();
        var inactive = customers.Where(c => !c.IsActive).Select(c => c.UserId).ToList();
        var used = new HashSet<int>();

        var index = 0;
        foreach (var kind in seed.Recipients)
        {
            var pool = kind switch
            {
                Kind.SkippedConsent => noConsent,
                Kind.SkippedInactive => inactive,
                _ => good,
            };
            var userId = pool.FirstOrDefault(id => !used.Contains(id));
            if (userId == 0)
                continue;
            used.Add(userId);
            index++;

            campaign.Recipients.Add(
                Recipient(campaign, seedIndex, kind, userId, prepared, index, now)
            );
        }

        return campaign;
    }

    private static CampaignRecipient Recipient(
        Campaign campaign,
        int seedIndex,
        Kind kind,
        int userId,
        DateTime preparedAt,
        int index,
        DateTime now
    )
    {
        var recipient = new CampaignRecipient
        {
            UserId = userId,
            CreatedAt = preparedAt,
            Status = CampaignRecipientStatus.Pending,
        };

        switch (kind)
        {
            case Kind.Sent:
            case Kind.Opened:
                var sentAt = Min(preparedAt.AddMinutes(index), now);
                recipient.Status = CampaignRecipientStatus.Sent;
                recipient.AttemptCount = kind == Kind.Opened && index % 2 == 0 ? 2 : 1;
                recipient.SentAt = sentAt;
                if (kind == Kind.Opened && campaign.Channel == CampaignChannel.Email)
                    recipient.FirstOpenedAt = Min(sentAt.AddMinutes(20 + index * 7), now);
                if (campaign.PromoDiscountType is not null)
                    recipient.Promotion = CampaignPromotionFactory.Build(
                        campaign,
                        userId,
                        $"CD-S{seedIndex}U{userId}",
                        sentAt
                    );
                break;
            case Kind.Retry:
                recipient.Status = CampaignRecipientStatus.Failed;
                recipient.AttemptCount = 1;
                recipient.NextAttemptAt = now.AddMinutes(5);
                recipient.LastError = RetryError;
                break;
            case Kind.Exhausted:
                recipient.Status = CampaignRecipientStatus.Failed;
                recipient.AttemptCount = MaxAttempts;
                recipient.LastError = ExhaustedError;
                break;
            case Kind.SkippedConsent:
                recipient.Status = CampaignRecipientStatus.Skipped;
                recipient.AttemptCount = 1;
                recipient.LastError = SkipNoConsent;
                break;
            case Kind.SkippedInactive:
                recipient.Status = CampaignRecipientStatus.Skipped;
                recipient.AttemptCount = 1;
                recipient.LastError = SkipInactiveUser;
                break;
        }

        return recipient;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
