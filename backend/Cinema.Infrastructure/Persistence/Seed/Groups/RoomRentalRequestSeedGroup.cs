using System.Security.Cryptography;
using System.Text;
using Cinema.Application.Caching;
using Cinema.Application.DTOs.RoomRentals;
using Cinema.Application.Services.RoomRentals;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class RoomRentalRequestSeedGroup : ISeedGroup
{
    public const string CodePrefix = "RR-SEED-";
    public const string TokenPrefix = "seed-room-rental-";

    private const int StepMinutes = 15;
    private const int MaxShiftDays = 14;

    private sealed record ComboItem(string Name, int Quantity);

    private sealed record Slot(
        CinemaRoom Room,
        RoomRentalRateSnapshot Rate,
        DateTime Start,
        DateTime End
    );

    private sealed class QuoteSpec
    {
        public required int HoursAgo { get; init; }
        public int ValidDays { get; init; } = 7;
        public bool Sent { get; init; } = true;
        public int? Attendees { get; init; }
        public ComboItem[] Combos { get; init; } = [];
        public RoomRentalQuoteExtraItem[] Extras { get; init; } = [];
        public decimal? DiscountPercent { get; init; }
        public decimal? DiscountAmount { get; init; }
        public string? DiscountReason { get; init; }
        public string? Note { get; init; }
    }

    private sealed class RequestSpec
    {
        public required int Number { get; init; }
        public required RoomRentalRequestStatus Status { get; init; }
        public required RoomRentalAudienceType Audience { get; init; }
        public required string FullName { get; init; }
        public string? Organization { get; init; }
        public required string Phone { get; init; }
        public required string Email { get; init; }
        public required int DayOffset { get; init; }
        public required TimeOnly Time { get; init; }
        public required int DurationMinutes { get; init; }
        public required int Attendees { get; init; }
        public required string ScreenType { get; init; }
        public int? MovieIndex { get; init; }
        public string? OwnContent { get; init; }
        public string? ComboRequest { get; init; }
        public string? Notes { get; init; }
        public required int CreatedHoursAgo { get; init; }
        public bool Flexible { get; init; }
        public string? StatusNote { get; init; }
        public QuoteSpec[] Quotes { get; init; } = [];

        public bool HoldsRoom =>
            Status
                is RoomRentalRequestStatus.Accepted
                    or RoomRentalRequestStatus.DepositPaid
                    or RoomRentalRequestStatus.FullyPaid
                    or RoomRentalRequestStatus.Completed;
    }

    private static readonly RoomRentalQuoteExtraItem LaptopHookup = new(
        "Kết nối máy tính trình chiếu",
        300_000m
    );
    private static readonly RoomRentalQuoteExtraItem Microphone = new(
        "Micro không dây và MC hỗ trợ",
        800_000m
    );
    private static readonly RoomRentalQuoteExtraItem Decoration = new(
        "Trang trí bóng bay và banner sinh nhật",
        500_000m
    );

    private static readonly RequestSpec[] Specs =
    [
        new()
        {
            Number = 1,
            Status = RoomRentalRequestStatus.Completed,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Lê Quốc Bảo",
            Organization = "Công ty TNHH Giải Pháp Số Việt",
            Phone = "0912345601",
            Email = "bao.le@giaiphapso.example.com",
            DayOffset = -21,
            Time = new TimeOnly(17, 0),
            DurationMinutes = 150,
            Attendees = 45,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            OwnContent = "Video tổng kết năm và họp mặt nhân viên",
            ComboRequest = "Bắp nước cho 45 người",
            Notes = "Cần micro không dây và kết nối laptop trình chiếu.",
            CreatedHoursAgo = 44 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 42 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Premium", 22)],
                    Extras = [LaptopHookup],
                    DiscountPercent = 5m,
                    DiscountReason = "Khách hàng doanh nghiệp",
                },
            ],
        },
        new()
        {
            Number = 2,
            Status = RoomRentalRequestStatus.Completed,
            Audience = RoomRentalAudienceType.School,
            FullName = "Phạm Thu Hương",
            Organization = "Trường THPT Nguyễn Thị Minh Khai",
            Phone = "0912345602",
            Email = "huong.pham@thptntmk.example.com",
            DayOffset = -12,
            Time = new TimeOnly(9, 30),
            DurationMinutes = 120,
            Attendees = 60,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 0,
            ComboRequest = "Mỗi học sinh một combo solo",
            Notes = "Hoạt động ngoại khóa cho khối 11.",
            CreatedHoursAgo = 30 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 28 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Solo", 60)],
                    DiscountAmount = 500_000m,
                    DiscountReason = "Hỗ trợ chương trình giáo dục",
                },
            ],
        },
        new()
        {
            Number = 3,
            Status = RoomRentalRequestStatus.Completed,
            Audience = RoomRentalAudienceType.FriendGroup,
            FullName = "Đặng Hoàng Nam",
            Phone = "0912345603",
            Email = "nam.dang@example.com",
            DayOffset = -6,
            Time = new TimeOnly(21, 0),
            DurationMinutes = 150,
            Attendees = 18,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            OwnContent = "Phim gia đình quay tại Đà Lạt",
            Notes = "Tiệc sinh nhật bất ngờ, mong được trang trí phòng.",
            CreatedHoursAgo = 20 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 18 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Couple", 9)],
                    Extras = [Decoration],
                },
            ],
        },
        new()
        {
            Number = 4,
            Status = RoomRentalRequestStatus.FullyPaid,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Trịnh Thanh Tùng",
            Organization = "Công ty Cổ phần Truyền thông Ánh Dương",
            Phone = "0912345604",
            Email = "tung.trinh@anhduong.example.com",
            DayOffset = 5,
            Time = new TimeOnly(14, 0),
            DurationMinutes = 180,
            Attendees = 80,
            ScreenType = RoomCatalogSeedGroup.ScreenTypeImax,
            MovieIndex = 1,
            ComboRequest = "Combo premium cho khách mời",
            Notes = "Sự kiện ra mắt sản phẩm, cần chạy thử trước 30 phút.",
            CreatedHoursAgo = 16 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 14 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Premium", 30)],
                    Extras = [Microphone],
                    DiscountPercent = 10m,
                    DiscountReason = "Ký hợp đồng thuê nhiều đợt",
                },
            ],
        },
        new()
        {
            Number = 5,
            Status = RoomRentalRequestStatus.DepositPaid,
            Audience = RoomRentalAudienceType.School,
            FullName = "Vũ Thị Lan Anh",
            Organization = "Trường Tiểu học Lê Văn Tám",
            Phone = "0912345605",
            Email = "lananh.vu@thlvt.example.com",
            DayOffset = 12,
            Time = new TimeOnly(8, 30),
            DurationMinutes = 120,
            Attendees = 50,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 1,
            Notes = "Chương trình khen thưởng học sinh giỏi.",
            CreatedHoursAgo = 12 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 9 * 24,
                    Attendees = 40,
                    Combos = [new("Combo Solo", 40)],
                },
                new()
                {
                    HoursAgo = 6 * 24,
                    ValidDays = 14,
                    Attendees = 50,
                    Combos = [new("Combo Solo", 50)],
                    DiscountPercent = 8m,
                    DiscountReason = "Ưu đãi trường học",
                    Note = "Cập nhật số lượng học sinh theo đề nghị của nhà trường.",
                },
            ],
        },
        new()
        {
            Number = 6,
            Status = RoomRentalRequestStatus.DepositPaid,
            Audience = RoomRentalAudienceType.FriendGroup,
            FullName = "Ngô Bảo Châu",
            Phone = "0912345606",
            Email = "chau.ngo@example.com",
            DayOffset = 20,
            Time = new TimeOnly(20, 0),
            DurationMinutes = 150,
            Attendees = 24,
            ScreenType = RoomCatalogSeedGroup.ScreenType3D,
            MovieIndex = 2,
            Notes = "Kỷ niệm ngày cưới, chiếu riêng cho hai bên gia đình.",
            CreatedHoursAgo = 9 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 8 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Couple", 12)],
                    Extras = [Decoration],
                },
            ],
        },
        new()
        {
            Number = 7,
            Status = RoomRentalRequestStatus.Accepted,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Hồ Minh Triết",
            Organization = "Công ty TNHH Logistics Nam Phương",
            Phone = "0912345607",
            Email = "triet.ho@namphuong.example.com",
            DayOffset = 9,
            Time = new TimeOnly(15, 0),
            DurationMinutes = 120,
            Attendees = 35,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 0,
            Notes = "Team building cuối quý.",
            CreatedHoursAgo = 6 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 4 * 24,
                    ValidDays = 10,
                    Combos = [new("Combo Premium", 18)],
                    Extras = [LaptopHookup],
                },
            ],
        },
        new()
        {
            Number = 8,
            Status = RoomRentalRequestStatus.Quoted,
            Audience = RoomRentalAudienceType.School,
            FullName = "Bùi Quang Huy",
            Organization = "Trường THCS Trần Quốc Toản",
            Phone = "0912345608",
            Email = "huy.bui@thcstqt.example.com",
            DayOffset = 16,
            Time = new TimeOnly(10, 0),
            DurationMinutes = 150,
            Attendees = 70,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 1,
            Notes = "Phần thưởng cho lớp đạt thành tích thi đua.",
            CreatedHoursAgo = 3 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 24,
                    Combos = [new("Combo Solo", 70)],
                },
            ],
        },
        new()
        {
            Number = 9,
            Status = RoomRentalRequestStatus.Quoted,
            Audience = RoomRentalAudienceType.FriendGroup,
            FullName = "Lý Gia Khang",
            Phone = "0912345609",
            Email = "khang.ly@example.com",
            DayOffset = 10,
            Time = new TimeOnly(19, 0),
            DurationMinutes = 150,
            Attendees = 12,
            ScreenType = RoomCatalogSeedGroup.ScreenType3D,
            OwnContent = "Trận chung kết giải game chiếu màn hình lớn",
            Flexible = true,
            CreatedHoursAgo = 7 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 5 * 24,
                    Combos = [new("Combo Couple", 6)],
                },
                new()
                {
                    HoursAgo = 24,
                    ValidDays = 10,
                    Combos = [new("Combo Couple", 6), new("Combo Caramel", 2)],
                    DiscountPercent = 5m,
                    DiscountReason = "Khách quen",
                    Note = "Đã thêm combo caramel theo yêu cầu.",
                },
            ],
        },
        new()
        {
            Number = 10,
            Status = RoomRentalRequestStatus.QuoteExpired,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Phan Đức Thịnh",
            Organization = "Công ty TNHH Dược phẩm Hòa Bình",
            Phone = "0912345610",
            Email = "thinh.phan@hoabinh.example.com",
            DayOffset = 4,
            Time = new TimeOnly(16, 0),
            DurationMinutes = 120,
            Attendees = 30,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 1,
            CreatedHoursAgo = 12 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 10 * 24,
                    ValidDays = 7,
                    Combos = [new("Combo Gia Đình", 10)],
                },
            ],
        },
        new()
        {
            Number = 11,
            Status = RoomRentalRequestStatus.Declined,
            Audience = RoomRentalAudienceType.FriendGroup,
            FullName = "Dương Khánh Linh",
            Phone = "0912345611",
            Email = "linh.duong@example.com",
            DayOffset = 14,
            Time = new TimeOnly(19, 30),
            DurationMinutes = 150,
            Attendees = 20,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 2,
            CreatedHoursAgo = 8 * 24,
            StatusNote = "Khách từ chối báo giá: vượt ngân sách dự kiến.",
            Quotes =
            [
                new()
                {
                    HoursAgo = 4 * 24,
                    Combos = [new("Combo Couple", 10)],
                },
            ],
        },
        new()
        {
            Number = 12,
            Status = RoomRentalRequestStatus.Cancelled,
            Audience = RoomRentalAudienceType.School,
            FullName = "Mai Thanh Vân",
            Organization = "Trường THPT Lê Quý Đôn",
            Phone = "0912345612",
            Email = "van.mai@thptlqd.example.com",
            DayOffset = 11,
            Time = new TimeOnly(14, 0),
            DurationMinutes = 120,
            Attendees = 40,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 0,
            CreatedHoursAgo = 14 * 24,
            StatusNote = "Khách hủy do trùng lịch hoạt động của trường.",
            Quotes =
            [
                new()
                {
                    HoursAgo = 8 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Solo", 40)],
                },
            ],
        },
        new()
        {
            Number = 13,
            Status = RoomRentalRequestStatus.Cancelled,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Cao Văn Hậu",
            Organization = "Công ty TNHH Nội thất Phúc Gia",
            Phone = "0912345613",
            Email = "hau.cao@phucgia.example.com",
            DayOffset = 2,
            Time = new TimeOnly(18, 0),
            DurationMinutes = 150,
            Attendees = 40,
            ScreenType = RoomCatalogSeedGroup.ScreenType3D,
            OwnContent = "Lễ tri ân khách hàng thân thiết",
            CreatedHoursAgo = 12 * 24,
            StatusNote = Messages.RoomRental_BalanceOverdueNote,
            Quotes =
            [
                new()
                {
                    HoursAgo = 10 * 24,
                    ValidDays = 14,
                    Combos = [new("Combo Premium", 20)],
                },
            ],
        },
        new()
        {
            Number = 14,
            Status = RoomRentalRequestStatus.New,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Tạ Hồng Phúc",
            Organization = "Công ty TNHH Phần mềm Sao Mai",
            Phone = "0912345614",
            Email = "phuc.ta@saomai.example.com",
            DayOffset = 25,
            Time = new TimeOnly(10, 0),
            DurationMinutes = 120,
            Attendees = 30,
            ScreenType = RoomCatalogSeedGroup.ScreenType2D,
            MovieIndex = 2,
            ComboRequest = "Bắp nước cho 30 người",
            Notes = "Linh hoạt ngày giờ, ưu tiên sáng các ngày trong tuần.",
            Flexible = true,
            CreatedHoursAgo = 5,
        },
        new()
        {
            Number = 15,
            Status = RoomRentalRequestStatus.Processing,
            Audience = RoomRentalAudienceType.Business,
            FullName = "Đinh Công Vinh",
            Organization = "Tập đoàn Xây dựng Long Hải",
            Phone = "0912345615",
            Email = "vinh.dinh@longhai.example.com",
            DayOffset = 18,
            Time = new TimeOnly(18, 30),
            DurationMinutes = 180,
            Attendees = 100,
            ScreenType = RoomCatalogSeedGroup.ScreenTypeImax,
            OwnContent = "Lễ kỷ niệm 15 năm thành lập công ty",
            ComboRequest = "Combo gia đình cho 100 khách",
            Notes = "Cần phòng lớn nhất và hỗ trợ kỹ thuật âm thanh.",
            CreatedHoursAgo = 2 * 24,
            Quotes =
            [
                new()
                {
                    HoursAgo = 6,
                    Sent = false,
                    Combos = [new("Combo Gia Đình", 25)],
                    Extras = [Microphone],
                    Note = "Bản nháp, chờ quản lý duyệt chiết khấu.",
                },
            ],
        },
    ];

    public string Name => "room-rental-requests";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;

        var existingCodes = (
            await db
                .RoomRentalRequests.Where(r => r.RequestCode.StartsWith(CodePrefix))
                .Select(r => r.RequestCode)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var pending = Specs.Where(s => !existingCodes.Contains(CodeOf(s))).ToList();
        if (pending.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var plan = await ShowtimeScheduler.LoadAsync(db, now, cancellationToken);
        var rates = (
            await db
                .RoomRentalRates.AsNoTracking()
                .Where(r => r.IsActive)
                .ToListAsync(cancellationToken)
        )
            .Select(RoomRentalRateSnapshot.From)
            .ToList();
        if (!plan.CanSchedule || rates.Count == 0)
        {
            context.Logger.LogWarning(
                "Skip seeding room rental requests: no rooms, movies or active rental rates."
            );
            return;
        }

        var settings = await db
            .CinemaSettings.AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        var depositPercent =
            settings?.RoomRentalDepositPercent ?? CinemaSettings.DefaultRoomRentalDepositPercent;
        var balanceDueDays =
            settings?.RoomRentalBalanceDueDaysBeforeEvent
            ?? CinemaSettings.DefaultRoomRentalBalanceDueDaysBeforeEvent;
        var tokenValidDays =
            settings?.RoomRentalTrackingTokenValidDays
            ?? CinemaSettings.DefaultRoomRentalTrackingTokenValidDays;
        var fullRefundDays =
            settings?.RoomRentalFullRefundDays ?? CinemaSettings.DefaultRoomRentalFullRefundDays;
        var partialRefundDays =
            settings?.RoomRentalPartialRefundDays
            ?? CinemaSettings.DefaultRoomRentalPartialRefundDays;
        var partialRefundPercent =
            settings?.RoomRentalPartialRefundPercent
            ?? CinemaSettings.DefaultRoomRentalPartialRefundPercent;

        var policyJson = RoomRentalCancellationPolicy.Serialize([
            new RoomRentalCancellationTierDto(fullRefundDays * 24, 100),
            new RoomRentalCancellationTierDto(partialRefundDays * 24, partialRefundPercent),
        ]);

        var combos = await db
            .Combos.AsNoTracking()
            .ToDictionaryAsync(c => c.Name, cancellationToken);
        var screenTypeIds = await db.ScreenTypes.ToDictionaryAsync(
            s => s.Name,
            s => s.ScreenTypeId,
            cancellationToken
        );

        var created = 0;
        foreach (var spec in pending)
        {
            var slot = FindSlot(plan, rates, spec, now);
            if (slot is null)
            {
                context.Logger.LogWarning(
                    "Skip room rental request {Code}: no free room slot near the requested time.",
                    CodeOf(spec)
                );
                continue;
            }

            if (spec.HoldsRoom)
                plan.Busy.Add(new ShowtimeSlot(slot.Room.RoomId, slot.Start, slot.End));

            var request = BuildRequest(
                spec,
                slot,
                plan,
                screenTypeIds,
                now,
                tokenValidDays
            );

            DateTime? lastQuoteAt = null;
            for (var i = 0; i < spec.Quotes.Length; i++)
            {
                var quote = BuildQuote(
                    spec,
                    spec.Quotes[i],
                    i + 1,
                    slot,
                    combos,
                    request.ContactEmail,
                    now,
                    depositPercent,
                    balanceDueDays,
                    policyJson
                );
                quote.Request = request;
                db.RoomRentalQuotes.Add(quote);
                lastQuoteAt = quote.CreatedAt;
            }

            request.UpdatedAt = ResolveUpdatedAt(spec, request, slot, lastQuoteAt, now);
            db.RoomRentalRequests.Add(request);
            created++;
        }

        if (created == 0)
            return;

        await db.SaveChangesAsync(cancellationToken);
        context.Logger.LogInformation("Seeded {Count} room rental requests.", created);
    }

    public static string CodeOf(int number) => $"{CodePrefix}{number:D3}";

    private static string CodeOf(RequestSpec spec) => CodeOf(spec.Number);

    private static string HashToken(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    private static RoomRentalRequest BuildRequest(
        RequestSpec spec,
        Slot slot,
        ShowtimePlan plan,
        Dictionary<string, int> screenTypeIds,
        DateTime now,
        int tokenValidDays
    )
    {
        var createdAt = now.AddHours(-spec.CreatedHoursAgo);
        var ownContent = spec.OwnContent is not null;
        int? movieId =
            !ownContent && spec.MovieIndex is { } index
                ? plan.Movies[index % plan.Movies.Count].MovieId
                : null;

        return new RoomRentalRequest
        {
            RequestCode = CodeOf(spec),
            FullName = spec.FullName,
            OrganizationName = spec.Organization,
            AudienceType = spec.Audience,
            ContactPhone = spec.Phone,
            ContactEmail = spec.Email,
            DesiredStartAt = slot.Start,
            FlexibleFromAt = spec.Flexible ? slot.Start.AddDays(-2) : null,
            FlexibleToAt = spec.Flexible ? slot.Start.AddDays(3) : null,
            AttendeeCount = spec.Attendees,
            MovieId = movieId,
            BringsOwnContent = ownContent,
            ContentNote = spec.OwnContent,
            ScreenTypeId = screenTypeIds.TryGetValue(spec.ScreenType, out var screenTypeId)
                ? screenTypeId
                : null,
            ComboRequest = spec.ComboRequest,
            Notes = spec.Notes,
            Status = spec.Status,
            StatusNote = spec.StatusNote,
            TrackingTokenHash = HashToken($"{TokenPrefix}{spec.Number:D3}"),
            TrackingTokenExpiresAt = createdAt.AddDays(tokenValidDays),
            ClientIpAddress = $"203.0.113.{10 + spec.Number}",
            ClientDeviceId = $"seed-device-{spec.Number:D3}",
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };
    }

    private static RoomRentalQuote BuildQuote(
        RequestSpec spec,
        QuoteSpec quoteSpec,
        int version,
        Slot slot,
        Dictionary<string, Combo> combos,
        string email,
        DateTime now,
        int depositPercent,
        int balanceDueDays,
        string policyJson
    )
    {
        var attendees = quoteSpec.Attendees ?? spec.Attendees;
        var comboItems = quoteSpec
            .Combos.Where(c => combos.ContainsKey(c.Name))
            .Select(c =>
            {
                var combo = combos[c.Name];
                return new RoomRentalQuoteCombo(combo.ComboId, combo.Name, combo.Price, c.Quantity);
            })
            .ToList();

        var build = RoomRentalQuoteCalculator.Build(
            slot.Rate,
            slot.Room.RoomName,
            spec.DurationMinutes,
            attendees,
            comboItems,
            quoteSpec.Extras,
            quoteSpec.DiscountAmount,
            quoteSpec.DiscountPercent,
            quoteSpec.DiscountReason
        );

        var createdAt = now.AddHours(-quoteSpec.HoursAgo);
        var balanceDueAt = slot.Start.AddDays(-balanceDueDays);
        if (balanceDueAt <= createdAt)
            balanceDueAt = createdAt.AddDays(1) < slot.Start
                ? createdAt.AddDays(1)
                : slot.Start.AddHours(-12);

        return new RoomRentalQuote
        {
            VersionNumber = version,
            RoomId = slot.Room.RoomId,
            RoomName = slot.Room.RoomName,
            RoomRentalRateId = slot.Rate.RoomRentalRateId,
            RoomRentalRateName = slot.Rate.Name,
            StartAt = slot.Start,
            DurationMinutes = spec.DurationMinutes,
            AttendeeCount = attendees,
            Subtotal = build.Subtotal,
            DiscountTotal = build.DiscountTotal,
            Total = build.Total,
            DepositPercent = depositPercent,
            DepositAmount = OrderPricing.RoundToDong(build.Total * depositPercent / 100m),
            ValidUntil = createdAt.AddDays(quoteSpec.ValidDays),
            BalanceDueAt = balanceDueAt,
            CancellationPolicyJson = policyJson,
            Note = quoteSpec.Note,
            SentAt = quoteSpec.Sent ? createdAt : null,
            SentToEmail = quoteSpec.Sent ? email : null,
            CreatedAt = createdAt,
            Lines =
            [
                .. build.Lines.Select(
                    (line, index) =>
                        new RoomRentalQuoteLine
                        {
                            SortOrder = index,
                            Kind = line.Kind,
                            Label = line.Label,
                            Quantity = line.Quantity,
                            UnitPrice = line.UnitPrice,
                            Amount = line.Amount,
                            ReferenceId = line.ReferenceId,
                        }
                ),
            ],
        };
    }

    private static DateTime ResolveUpdatedAt(
        RequestSpec spec,
        RoomRentalRequest request,
        Slot slot,
        DateTime? lastQuoteAt,
        DateTime now
    )
    {
        var activity = lastQuoteAt is { } quoteAt && quoteAt > request.CreatedAt
            ? quoteAt
            : request.CreatedAt;
        var updated = spec.Status switch
        {
            RoomRentalRequestStatus.Completed => slot.End,
            RoomRentalRequestStatus.New or RoomRentalRequestStatus.Processing => activity,
            _ => activity.AddHours(6),
        };
        return updated > now ? now : updated;
    }

    private static Slot? FindSlot(
        ShowtimePlan plan,
        IReadOnlyList<RoomRentalRateSnapshot> rates,
        RequestSpec spec,
        DateTime now
    )
    {
        var direction = spec.DayOffset < 0 ? -1 : 1;
        var rooms = plan
            .Rooms.OrderBy(r => r.ScreenType?.Name == spec.ScreenType ? 0 : 1)
            .ThenBy(r => r.RoomId)
            .ToList();
        var starts = Enumerable
            .Range(0, 24 * 60 / StepMinutes)
            .Select(i => TimeOnly.MinValue.AddMinutes(i * StepMinutes))
            .Where(t => t >= plan.Opening)
            .OrderBy(t => Math.Abs((t - spec.Time).TotalMinutes))
            .ToList();
        var earliestFuture = now.AddHours(plan.MinLeadHours);

        for (var shift = 0; shift <= MaxShiftDays; shift++)
        {
            var day = ShowtimeScheduler.LocalDay(now, spec.DayOffset + shift * direction);
            var close = BusinessTime.ToUtc(
                plan.Closing <= plan.Opening ? day.AddDays(1) : day,
                plan.Closing
            );

            foreach (var room in rooms)
            {
                foreach (var time in starts)
                {
                    var rate = RoomRentalRateMatcher.Find(
                        rates,
                        room.RoomId,
                        time,
                        spec.DurationMinutes
                    );
                    if (rate is null)
                        continue;

                    var start = BusinessTime.ToUtc(day, time);
                    var runEnd = start.AddMinutes(spec.DurationMinutes);
                    if (runEnd > close)
                        continue;

                    var end = runEnd.AddMinutes(plan.BufferMinutes);
                    if (direction > 0 ? start <= earliestFuture : end >= now)
                        continue;

                    if (!plan.IsFree(room.RoomId, start, end))
                        continue;

                    return new Slot(room, rate, start, end);
                }
            }
        }

        return null;
    }
}
