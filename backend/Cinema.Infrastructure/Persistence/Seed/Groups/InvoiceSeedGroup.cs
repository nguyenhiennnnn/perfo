using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class InvoiceSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260404;
    private const string InvoiceSeries = "1C26TCM";
    private const int AdjustmentMinGapHours = 4;
    private const int OlderThanDays = 5;

    private enum Kind
    {
        Pending,
        Issued,
        Flagged,
        Resolved,
        Rejected,
        Resubmitted,
    }

    private sealed record ProfileSeed(
        string OwnerEmail,
        string TaxCode,
        string CompanyName,
        string Address,
        string Email,
        bool Updated = false,
        bool Deleted = false
    );

    private sealed record CounterSeed(
        string TaxCode,
        string CompanyName,
        string Address,
        string Email
    );

    private sealed record Spec(Kind Kind, bool Counter = false, bool DeletedProfile = false);

    private sealed record OrderRow(int OrderId, int? UserId, DateTime PaidAt);

    private sealed record RefundRow(int Id, DateTime At, decimal Amount);

    private static readonly ProfileSeed[] ProfileSeeds =
    [
        new(
            SeedEmails.Customer1,
            "0312345678",
            "Công ty TNHH Giải Pháp Số Minh Long",
            "25 Nguyễn Huệ, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh",
            "ketoan.minhlong@invoice.cinema.local"
        ),
        new(
            SeedEmails.Customer1,
            "0109876543-001",
            "Công ty Cổ phần Truyền Thông Sao Mai - Chi nhánh Hà Nội",
            "88 Láng Hạ, Phường Láng Hạ, Quận Đống Đa, Hà Nội",
            "hoadon.saomai@invoice.cinema.local",
            Updated: true
        ),
        new(
            SeedEmails.Customer2,
            "0401234567",
            "Công ty TNHH Du Lịch Biển Xanh",
            "12 Bạch Đằng, Phường Hải Châu 1, Quận Hải Châu, Đà Nẵng",
            "ketoan.bienxanh@invoice.cinema.local"
        ),
        new(
            SeedEmails.Customer2,
            "0501112223",
            "Công ty TNHH Thương Mại Phú Gia (đã ngừng hoạt động)",
            "5 Trần Phú, Phường Ninh Xá, TP. Bắc Ninh, Bắc Ninh",
            "ketoan.phugia@invoice.cinema.local",
            Deleted: true
        ),
        new(
            SeedEmails.Customer3,
            "0310009991",
            "Công ty TNHH Xây Dựng An Khang",
            "142 Điện Biên Phủ, Phường 25, Quận Bình Thạnh, TP. Hồ Chí Minh",
            "ketoan.ankhang@invoice.cinema.local"
        ),
        new(
            SeedEmails.Customer4,
            "0314567890",
            "Công ty Cổ phần Công Nghệ Hoa Sen",
            "Tòa nhà Etown, 364 Cộng Hòa, Phường 13, Quận Tân Bình, TP. Hồ Chí Minh",
            "hoadon.hoasen@invoice.cinema.local"
        ),
    ];

    private static readonly CounterSeed[] CounterSeeds =
    [
        new(
            "0108765432",
            "Công ty TNHH Dịch Vụ Sự Kiện Ánh Dương",
            "37 Hoàng Quốc Việt, Phường Nghĩa Đô, Quận Cầu Giấy, Hà Nội",
            "ketoan.anhduong@invoice.cinema.local"
        ),
        new(
            "0316789012",
            "Công ty Cổ phần Thực Phẩm Bình An",
            "210 Nguyễn Văn Linh, Phường Tân Thuận Tây, Quận 7, TP. Hồ Chí Minh",
            "hoadon.binhan@invoice.cinema.local"
        ),
        new(
            "0200456789-002",
            "Công ty TNHH Vận Tải Hải Âu - Chi nhánh Hải Phòng",
            "9 Lạch Tray, Phường Lạch Tray, Quận Ngô Quyền, Hải Phòng",
            "ketoan.haiau@invoice.cinema.local"
        ),
    ];

    private static readonly string[] RejectReasons =
    [
        "Mã số thuế không khớp với tên đơn vị trên cổng thông tin thuế, vui lòng kiểm tra và gửi lại.",
        "Địa chỉ đơn vị chưa đầy đủ theo đăng ký kinh doanh, vui lòng bổ sung.",
        "Đơn hàng đã quá thời hạn xuất hóa đơn theo quy định của rạp.",
    ];

    private static readonly string[] AdjustmentNotes =
    [
        "Đã lập hóa đơn điều chỉnh giảm theo số tiền hoàn và gửi lại cho khách.",
        "Đã thông báo kế toán khách hàng và xuất hóa đơn điều chỉnh.",
    ];

    private static readonly Spec[] Specs =
    [
        new(Kind.Flagged),
        new(Kind.Flagged, Counter: true),
        new(Kind.Resolved),
        new(Kind.Issued, DeletedProfile: true),
        new(Kind.Issued),
        new(Kind.Issued, Counter: true),
        new(Kind.Resubmitted),
        new(Kind.Rejected),
        new(Kind.Rejected, Counter: true),
        new(Kind.Pending),
        new(Kind.Pending),
        new(Kind.Pending, Counter: true),
    ];

    public string Name => "invoices";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        if (
            await db.InvoiceProfiles.IgnoreQueryFilters().AnyAsync(cancellationToken)
            || await db.InvoiceRequests.AnyAsync(cancellationToken)
        )
            return;

        var emails = new[]
        {
            SeedEmails.Admin,
            SeedEmails.Manager,
            SeedEmails.Employee,
            SeedEmails.ShiftLead,
            SeedEmails.Customer1,
            SeedEmails.Customer2,
            SeedEmails.Customer3,
            SeedEmails.Customer4,
        };
        var users = await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email))
            .Select(u => new { u.UserId, u.Email })
            .ToDictionaryAsync(u => u.Email, u => u.UserId, cancellationToken);
        if (!users.TryGetValue(SeedEmails.Admin, out var adminId))
            return;

        var staffIds = new[] { SeedEmails.Employee, SeedEmails.Manager, SeedEmails.ShiftLead }
            .Where(users.ContainsKey)
            .Select(e => users[e])
            .DefaultIfEmpty(adminId)
            .ToList();

        var windowDays =
            await db
                .CinemaSettings.AsNoTracking()
                .Select(s => (int?)s.InvoiceRequestWindowDays)
                .FirstOrDefaultAsync(cancellationToken)
            ?? CinemaSettings.DefaultInvoiceRequestWindowDays;

        var now = DateTime.UtcNow;
        var random = new Random(RandomSeed);

        var profiles = ProfileSeeds
            .Where(p => users.ContainsKey(p.OwnerEmail))
            .Select(p => (Seed: p, Entity: new InvoiceProfile
            {
                UserId = users[p.OwnerEmail],
                TaxCode = p.TaxCode,
                CompanyName = p.CompanyName,
                Address = p.Address,
                Email = p.Email,
                IsDeleted = p.Deleted,
            }))
            .ToList();

        var orders = await LoadOrdersAsync(db, random, cancellationToken);
        var refunds = await LoadRefundsAsync(db, cancellationToken);
        var profileUsers = profiles.Select(p => p.Entity.UserId).ToHashSet();
        var deletedUsers = profiles.Where(p => p.Seed.Deleted).Select(p => p.Entity.UserId).ToHashSet();
        var used = new HashSet<int>();
        var requests = new List<InvoiceRequest>();
        var invoiceSequence = 0;
        var counterIndex = 0;
        var staffIndex = 0;

        foreach (var spec in Specs)
        {
            var order = Pick(spec, orders, refunds, profileUsers, deletedUsers, used, now, windowDays);
            if (order is null)
                continue;

            used.Add(order.OrderId);
            InvoiceProfile? profile = null;
            string taxCode,
                company,
                address,
                email;
            int requestedBy;
            if (spec.Counter)
            {
                var counter = CounterSeeds[counterIndex++ % CounterSeeds.Length];
                (taxCode, company, address, email) = (
                    counter.TaxCode,
                    counter.CompanyName,
                    counter.Address,
                    counter.Email
                );
                requestedBy = staffIds[staffIndex++ % staffIds.Count];
            }
            else
            {
                var owned = profiles
                    .Where(p => p.Entity.UserId == order.UserId && p.Seed.Deleted == spec.DeletedProfile)
                    .Select(p => p.Entity)
                    .ToList();
                profile = owned[random.Next(owned.Count)];
                (taxCode, company, address, email) = (
                    profile.TaxCode,
                    profile.CompanyName,
                    profile.Address,
                    profile.Email
                );
                requestedBy = profile.UserId;
            }

            InvoiceRequest Create(DateTime createdAt, InvoiceRequestStatus status) =>
                new()
                {
                    OrderId = order.OrderId,
                    InvoiceProfile = profile,
                    TaxCode = taxCode,
                    CompanyName = company,
                    Address = address,
                    Email = email,
                    Status = status,
                    RequestedByUserId = requestedBy,
                    CreatedAt = createdAt,
                };

            void Issue(InvoiceRequest request, DateTime processedAt)
            {
                request.Status = InvoiceRequestStatus.Issued;
                request.InvoiceNumber = $"{InvoiceSeries}-{++invoiceSequence:D7}";
                request.IssuedByUserId = adminId;
                request.ProcessedAt = processedAt;
            }

            void Reject(InvoiceRequest request, DateTime processedAt)
            {
                request.Status = InvoiceRequestStatus.Rejected;
                request.RejectReason = RejectReasons[random.Next(RejectReasons.Length)];
                request.IssuedByUserId = adminId;
                request.ProcessedAt = processedAt;
            }

            var orderRefunds = refunds.GetValueOrDefault(order.OrderId) ?? [];
            switch (spec.Kind)
            {
                case Kind.Pending:
                {
                    var maxDelay = Math.Min(36 * 60, (int)(now - order.PaidAt).TotalMinutes - 60);
                    var createdAt = order.PaidAt.AddMinutes(Between(random, 20, maxDelay));
                    requests.Add(Create(createdAt, InvoiceRequestStatus.Pending));
                    break;
                }
                case Kind.Issued:
                {
                    var createdAt = order.PaidAt.AddMinutes(Between(random, 30, 24 * 60));
                    var request = Create(createdAt, InvoiceRequestStatus.Issued);
                    Issue(request, createdAt.AddMinutes(Between(random, 60, 36 * 60)));
                    requests.Add(request);
                    break;
                }
                case Kind.Rejected:
                {
                    var createdAt = order.PaidAt.AddMinutes(Between(random, 30, 24 * 60));
                    var request = Create(createdAt, InvoiceRequestStatus.Rejected);
                    Reject(request, createdAt.AddMinutes(Between(random, 60, 24 * 60)));
                    requests.Add(request);
                    break;
                }
                case Kind.Resubmitted:
                {
                    var firstAt = order.PaidAt.AddMinutes(Between(random, 30, 24 * 60));
                    var first = Create(firstAt, InvoiceRequestStatus.Rejected);
                    Reject(first, firstAt.AddMinutes(Between(random, 60, 24 * 60)));
                    var secondAt = first.ProcessedAt!.Value.AddMinutes(Between(random, 60, 12 * 60));
                    var second = Create(secondAt, InvoiceRequestStatus.Issued);
                    Issue(second, secondAt.AddMinutes(Between(random, 60, 24 * 60)));
                    requests.Add(first);
                    requests.Add(second);
                    break;
                }
                default:
                {
                    var firstRefund = orderRefunds[0].At;
                    var latest = orderRefunds[^1];
                    var window = (int)(firstRefund - order.PaidAt).TotalMinutes - 3 * 60;
                    var createdAt = order.PaidAt.AddMinutes(Between(random, 30, window));
                    var request = Create(createdAt, InvoiceRequestStatus.Issued);
                    Issue(request, createdAt.AddMinutes(Between(random, 20, 90)));
                    request.NeedsAdjustment = true;
                    request.AdjustmentFlaggedAt = latest.At;
                    request.AdjustmentRefundTransactionId = latest.Id;
                    request.AdjustmentRefundAmount = Math.Round(
                        orderRefunds.Sum(r => r.Amount),
                        0,
                        MidpointRounding.AwayFromZero
                    );
                    if (spec.Kind == Kind.Resolved)
                    {
                        request.NeedsAdjustment = false;
                        var resolvedAt = latest.At.AddMinutes(Between(random, 120, 48 * 60));
                        request.AdjustmentResolvedAt = resolvedAt > now.AddMinutes(-5)
                            ? now.AddMinutes(-5)
                            : resolvedAt;
                        request.AdjustmentResolvedByUserId = adminId;
                        request.AdjustmentNote = AdjustmentNotes[random.Next(AdjustmentNotes.Length)];
                    }

                    requests.Add(request);
                    break;
                }
            }
        }

        var entities = profiles.Select(p => p.Entity).ToList();
        foreach (var (seed, profile) in profiles)
            ApplyProfileDates(profile, seed, requests, now, random);

        db.InvoiceProfiles.AddRange(entities);
        db.InvoiceRequests.AddRange(requests);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Profiles} invoice profiles and {Requests} invoice requests (pending {Pending}, issued {Issued}, rejected {Rejected}, needs adjustment {Adjustment}).",
            entities.Count,
            requests.Count,
            requests.Count(r => r.Status == InvoiceRequestStatus.Pending),
            requests.Count(r => r.Status == InvoiceRequestStatus.Issued),
            requests.Count(r => r.Status == InvoiceRequestStatus.Rejected),
            requests.Count(r => r.NeedsAdjustment)
        );
    }

    private static void ApplyProfileDates(
        InvoiceProfile profile,
        ProfileSeed seed,
        List<InvoiceRequest> requests,
        DateTime now,
        Random random
    )
    {
        var linked = requests.Where(r => ReferenceEquals(r.InvoiceProfile, profile)).ToList();
        profile.CreatedAt =
            linked.Count > 0
                ? linked.Min(r => r.CreatedAt).AddMinutes(-Between(random, 60, 48 * 60))
                : now.AddDays(-14);
        if (seed.Updated)
            profile.UpdatedAt = profile.CreatedAt.AddMinutes(30);

        if (!seed.Deleted)
            return;

        var lastActivity =
            linked.Count > 0 ? linked.Max(r => r.ProcessedAt ?? r.CreatedAt) : profile.CreatedAt;
        var deletedAt = lastActivity.AddMinutes(Between(random, 120, 48 * 60));
        if (deletedAt > now.AddMinutes(-30))
            deletedAt = now.AddMinutes(-30);
        if (deletedAt <= lastActivity)
            deletedAt = lastActivity.AddMinutes(1);
        profile.DeletedAt = deletedAt;
    }

    private static OrderRow? Pick(
        Spec spec,
        List<OrderRow> orders,
        Dictionary<int, List<RefundRow>> refunds,
        HashSet<int> profileUsers,
        HashSet<int> deletedUsers,
        HashSet<int> used,
        DateTime now,
        int windowDays
    )
    {
        var older = now.AddDays(-OlderThanDays);
        var recentFrom = now.AddDays(-Math.Max(windowDays - 1, 1));
        var recentTo = now.AddHours(-3);
        var sixHoursAgo = now.AddHours(-6);

        bool Owner(OrderRow o) =>
            spec.Counter
                ? o.UserId is null
                : o.UserId is { } id && profileUsers.Contains(id);

        bool OwnerOfDeleted(OrderRow o) => o.UserId is { } id && deletedUsers.Contains(id);

        bool NoRefund(OrderRow o) => !refunds.ContainsKey(o.OrderId);

        bool Adjustable(OrderRow o) =>
            refunds.TryGetValue(o.OrderId, out var list)
            && list.Count > 0
            && (list[0].At - o.PaidAt).TotalHours >= AdjustmentMinGapHours;

        return orders.FirstOrDefault(o =>
            !used.Contains(o.OrderId)
            && Owner(o)
            && (!spec.DeletedProfile || OwnerOfDeleted(o))
            && (
                spec.Kind switch
                {
                    Kind.Pending => NoRefund(o) && o.PaidAt >= recentFrom && o.PaidAt <= recentTo,
                    Kind.Flagged => Adjustable(o),
                    Kind.Resolved => Adjustable(o) && refunds[o.OrderId][^1].At <= sixHoursAgo,
                    _ => NoRefund(o) && o.PaidAt <= older,
                }
            )
        );
    }

    private static async Task<List<OrderRow>> LoadOrdersAsync(
        AppDbContext db,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Status == OrderStatus.Confirmed
                && (o.Type == OrderType.Ticket || o.Type == OrderType.Combo)
            )
            .Select(o => new
            {
                o.OrderId,
                o.UserId,
                PaidAt = o
                    .PaymentTransactions.Where(t =>
                        t.Type == PaymentTransactionType.Charge && t.Status == PaymentStatus.Success
                    )
                    .Max(t => (DateTime?)(t.CompletedAt ?? t.CreatedAt)),
            })
            .ToListAsync(cancellationToken);

        return rows.Where(r => r.PaidAt != null)
            .Select(r => new OrderRow(r.OrderId, r.UserId, r.PaidAt!.Value))
            .OrderBy(_ => random.Next())
            .ToList();
    }

    private static async Task<Dictionary<int, List<RefundRow>>> LoadRefundsAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Refund
                && t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.Amount > 0m
            )
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.OrderId,
                t.Amount,
                At = t.CompletedAt!.Value,
            })
            .ToListAsync(cancellationToken);

        return rows.GroupBy(r => r.OrderId)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.OrderBy(r => r.At)
                        .ThenBy(r => r.PaymentTransactionId)
                        .Select(r => new RefundRow(r.PaymentTransactionId, r.At, r.Amount))
                        .ToList()
            );
    }

    private static int Between(Random random, int min, int max) =>
        random.Next(min, Math.Max(max, min + 1));
}
