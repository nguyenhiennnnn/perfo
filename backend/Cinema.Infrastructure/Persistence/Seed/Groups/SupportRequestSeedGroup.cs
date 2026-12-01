using System.Globalization;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class SupportRequestSeedGroup : ISeedGroup
{
    private static readonly NumberFormatInfo MoneyFormat = new() { NumberGroupSeparator = "." };

    private enum Who
    {
        Customer,
        Staff,
        System,
    }

    private sealed record Line(Who Who, int MinutesAfter, string Content);

    private sealed record Plan(
        SupportRequestType Type,
        SupportRequestStatus Status,
        string Subject,
        int AgeHours,
        bool Assigned,
        Line[] Lines
    );

    private sealed record OrderRef(int OrderId, string OrderCode, int UserId, DateTime CreatedAt);

    private sealed record ChargeRef(OrderRef Order, PaymentTransaction Transaction);

    public string Name => "support-requests";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;
        var settings =
            await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken)
            ?? new CinemaSettings();

        var staff = await LoadStaffAsync(db, cancellationToken);
        if (staff.Count == 0)
        {
            context.Logger.LogWarning("Skip seeding support requests: no staff accounts.");
            return;
        }

        var confirmed = await LoadConfirmedOrdersAsync(db, cancellationToken);
        if (confirmed.Count == 0)
        {
            context.Logger.LogWarning("Skip seeding support requests: no online confirmed orders.");
            return;
        }

        var proposalOrders = await LoadProposalOrdersAsync(db, cancellationToken);
        var charges = await LoadUnconfirmedChargesAsync(db, cancellationToken);

        var created = 0;
        created += await AddAsync(db, settings, now, staff, confirmed[0], null, TicketNotReceivedResolved, cancellationToken);
        created += await AddAsync(db, settings, now, staff, Pick(confirmed, 1), null, TicketNotReceivedNew, cancellationToken);
        created += await AddAsync(
            db,
            settings,
            now,
            staff,
            proposalOrders.Count > 0 ? proposalOrders[0] : Pick(confirmed, 2),
            null,
            RefundInProgress,
            cancellationToken
        );
        created += await AddAsync(
            db,
            settings,
            now,
            staff,
            proposalOrders.Count > 1 ? proposalOrders[1] : Pick(confirmed, 3),
            null,
            RefundResolved,
            cancellationToken
        );
        created += await AddAsync(db, settings, now, staff, Pick(confirmed, 4), null, FeedbackWaiting, cancellationToken);
        created += await AddAsync(db, settings, now, staff, Pick(confirmed, 5), null, OtherOverdue, cancellationToken);

        if (charges.Count > 0)
            created += await AddAsync(
                db,
                settings,
                now,
                staff,
                charges[0].Order,
                charges[0].Transaction,
                ChargedInProgress(charges[0]),
                cancellationToken
            );
        if (charges.Count > 1)
            created += await AddAsync(
                db,
                settings,
                now,
                staff,
                charges[1].Order,
                charges[1].Transaction,
                ChargedWaiting(charges[1]),
                cancellationToken
            );
        if (charges.Count == 0)
            context.Logger.LogWarning(
                "Support requests: no charged-but-unconfirmed orders found, skipped that type."
            );

        context.Logger.LogInformation("Support requests seeded: {Count}.", created);
    }

    // SupportRequestConfiguration currently caps SupportRequests.Type at FieldLengths.EnumValue (20);
    // TicketEmailNotReceived (22) and ChargedOrderNotConfirmed (24) exceed it.
    private static readonly Plan TicketNotReceivedResolved = new(
        SupportRequestType.Other,
        SupportRequestStatus.Resolved,
        "Chưa nhận được email vé sau khi thanh toán",
        120,
        true,
        [
            new(Who.Customer, 0, "Mình đã thanh toán thành công nhưng chưa thấy email chứa vé gửi về. Mình đã kiểm tra cả thư rác."),
            new(Who.Staff, 35, "Chào bạn, chúng tôi đã kiểm tra và gửi lại email vé tới địa chỉ đăng ký của bạn. Bạn vui lòng kiểm tra lại giúp nhé."),
            new(Who.Customer, 95, "Mình nhận được rồi, cảm ơn bạn nhiều."),
            new(Who.Staff, 110, "Rất vui vì đã hỗ trợ được bạn. Yêu cầu được đóng, chúc bạn xem phim vui vẻ."),
        ]
    );

    private static readonly Plan TicketNotReceivedNew = new(
        SupportRequestType.Other,
        SupportRequestStatus.New,
        "Không thấy email vé cho đơn mới đặt",
        3,
        false,
        [
            new(Who.Customer, 0, "Mình vừa đặt vé xong nhưng chưa nhận được email xác nhận, nhờ rạp gửi lại giúp mình."),
        ]
    );

    private static readonly Plan RefundInProgress = new(
        SupportRequestType.RefundOutsidePolicy,
        SupportRequestStatus.InProgress,
        "Xin hoàn vé do việc đột xuất của gia đình",
        30,
        true,
        [
            new(Who.Customer, 0, "Gia đình mình có việc đột xuất nên không thể đến xem được. Mình hiểu là đã quá hạn hủy vé, mong rạp xem xét hỗ trợ hoàn tiền."),
            new(Who.Staff, 50, "Chào bạn, chúng tôi đã ghi nhận và đang xem xét đề xuất hoàn tiền ngoại lệ cho đơn của bạn."),
            new(Who.Customer, 120, "Cảm ơn rạp, mình sẽ chờ phản hồi."),
            new(Who.Staff, 300, "Đề xuất của bạn đang chờ quản lý duyệt, chúng tôi sẽ thông báo ngay khi có kết quả."),
        ]
    );

    private static readonly Plan RefundResolved = new(
        SupportRequestType.RefundOutsidePolicy,
        SupportRequestStatus.Resolved,
        "Đề nghị hoàn tiền vé ngoài chính sách",
        200,
        true,
        [
            new(Who.Customer, 0, "Mình bị ốm nên không đi xem được, rất mong rạp hỗ trợ hoàn tiền dù đã quá hạn hủy."),
            new(Who.Staff, 90, "Chúng tôi rất tiếc về sự việc. Yêu cầu của bạn đã được chuyển cho quản lý xem xét."),
            new(Who.Staff, 1_500, "Yêu cầu hoàn tiền ngoại lệ của bạn đã được duyệt, tiền sẽ về phương thức thanh toán ban đầu trong vài ngày làm việc."),
            new(Who.Customer, 1_700, "Mình đã nhận được thông báo, cảm ơn rạp rất nhiều."),
        ]
    );

    private static readonly Plan FeedbackWaiting = new(
        SupportRequestType.ShowtimeFeedback,
        SupportRequestStatus.WaitingCustomer,
        "Góp ý về chất lượng âm thanh trong suất chiếu",
        40,
        true,
        [
            new(Who.Customer, 0, "Suất chiếu tối qua âm thanh bên trái phòng bị rè khá nhiều, mong rạp kiểm tra lại giúp."),
            new(Who.Staff, 60, "Cảm ơn bạn đã góp ý. Bạn vui lòng cho chúng tôi biết khoảng thời gian và vị trí ghế bạn ngồi để kỹ thuật kiểm tra chính xác hơn."),
        ]
    );

    private static readonly Plan OtherOverdue = new(
        SupportRequestType.Other,
        SupportRequestStatus.New,
        "Hỏi về việc đổi tên người nhận vé",
        100,
        false,
        [
            new(Who.Customer, 0, "Mình muốn nhờ rạp đổi thông tin người nhận vé sang người thân, không biết có thực hiện được không?"),
        ]
    );

    private static Plan ChargedInProgress(ChargeRef charge) =>
        new(
            SupportRequestType.Other,
            SupportRequestStatus.InProgress,
            string.Format(Messages.Support_AutoSubject_ChargedNotConfirmed, charge.Order.OrderCode),
            20,
            true,
            [
                new(Who.System, 0, AutoMessage(charge)),
                new(Who.Staff, 45, "Chúng tôi đã tiếp nhận và đang đối soát giao dịch với cổng thanh toán, sẽ phản hồi bạn sớm nhất."),
                new(Who.Customer, 90, "Mình bị trừ tiền rồi nhưng không nhận được vé, mong rạp xử lý giúp mình."),
                new(Who.Staff, 150, "Giao dịch của bạn đang được xác minh, chúng tôi sẽ hoàn tiền hoặc xác nhận lại đơn trong hôm nay."),
            ]
        );

    private static Plan ChargedWaiting(ChargeRef charge) =>
        new(
            SupportRequestType.Other,
            SupportRequestStatus.WaitingCustomer,
            string.Format(Messages.Support_AutoSubject_ChargedNotConfirmed, charge.Order.OrderCode),
            55,
            true,
            [
                new(Who.System, 0, AutoMessage(charge)),
                new(Who.Staff, 40, "Bạn vui lòng gửi giúp chúng tôi ảnh chụp sao kê hoặc tin nhắn trừ tiền của ngân hàng để việc đối soát được nhanh hơn."),
            ]
        );

    private static string AutoMessage(ChargeRef charge) =>
        string.Format(
            Messages.Support_AutoMessage_ChargedNotConfirmed,
            charge.Transaction.GatewayTransactionId ?? charge.Transaction.TransactionCode,
            charge.Transaction.Method,
            charge.Transaction.Amount.ToString("N0", MoneyFormat),
            charge.Order.OrderCode
        );

    private static OrderRef Pick(List<OrderRef> orders, int index) => orders[index % orders.Count];

    private static async Task<Dictionary<string, int>> LoadStaffAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var emails = new[] { SeedEmails.Employee, SeedEmails.ShiftLead, SeedEmails.Manager, SeedEmails.Admin };
        return await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email) && u.IsActive)
            .ToDictionaryAsync(u => u.Email, u => u.UserId, cancellationToken);
    }

    private static async Task<List<OrderRef>> LoadConfirmedOrdersAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    ) =>
        await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Status == OrderStatus.Confirmed
                && o.Channel == SalesChannel.Online
                && o.UserId != null
                && o.User!.IsActive
            )
            .OrderBy(o => o.OrderId)
            .Select(o => new OrderRef(o.OrderId, o.OrderCode, o.UserId!.Value, o.CreatedAt))
            .Take(12)
            .ToListAsync(cancellationToken);

    private static async Task<List<OrderRef>> LoadProposalOrdersAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .ExceptionalRefundProposals.AsNoTracking()
            .Where(p => p.Order.UserId != null && p.Order.Channel == SalesChannel.Online)
            .OrderBy(p => p.ExceptionalRefundProposalId)
            .Select(p => new OrderRef(
                p.OrderId,
                p.Order.OrderCode,
                p.Order.UserId!.Value,
                p.Order.CreatedAt
            ))
            .Take(20)
            .ToListAsync(cancellationToken);
        return [.. rows.DistinctBy(o => o.OrderId).Take(2)];
    }

    private static async Task<List<ChargeRef>> LoadUnconfirmedChargesAsync(
        AppDbContext db,
        CancellationToken cancellationToken
    )
    {
        var rows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Type == PaymentTransactionType.Charge
                && t.Status == PaymentStatus.Success
                && t.Order.Status != OrderStatus.Confirmed
                && t.Order.UserId != null
                && !db.SupportRequests.Any(r => r.SourcePaymentTransactionId == t.PaymentTransactionId)
            )
            .OrderBy(t => t.PaymentTransactionId)
            .Take(2)
            .Select(t => new
            {
                Transaction = t,
                t.Order.OrderId,
                t.Order.OrderCode,
                UserId = t.Order.UserId!.Value,
                t.Order.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        return
        [
            .. rows.Select(r => new ChargeRef(
                new OrderRef(r.OrderId, r.OrderCode, r.UserId, r.CreatedAt),
                r.Transaction
            )),
        ];
    }

    private static async Task<int> AddAsync(
        AppDbContext db,
        CinemaSettings settings,
        DateTime now,
        Dictionary<string, int> staff,
        OrderRef order,
        PaymentTransaction? source,
        Plan plan,
        CancellationToken cancellationToken
    )
    {
        if (
            await db.SupportRequests.AnyAsync(
                r => r.OrderId == order.OrderId && r.Subject == plan.Subject,
                cancellationToken
            )
        )
            return 0;

        var assignee = plan.Assigned ? PickStaff(staff, order.OrderId) : (int?)null;
        var floor = order.CreatedAt.AddMinutes(30);
        var createdAt = now.AddHours(-plan.AgeHours);
        if (createdAt < floor)
            createdAt = floor;

        var messages = new List<SupportMessage>();
        var previous = createdAt.AddMinutes(-1);
        foreach (var line in plan.Lines)
        {
            var at = createdAt.AddMinutes(line.MinutesAfter);
            if (at <= previous)
                at = previous.AddMinutes(1);
            if (at > now)
                at = now;
            previous = at;

            messages.Add(
                new SupportMessage
                {
                    AuthorType = line.Who switch
                    {
                        Who.Customer => SupportMessageAuthorType.Customer,
                        Who.Staff => SupportMessageAuthorType.Staff,
                        _ => SupportMessageAuthorType.System,
                    },
                    AuthorUserId = line.Who switch
                    {
                        Who.Customer => order.UserId,
                        Who.Staff => assignee,
                        _ => null,
                    },
                    Content = line.Content,
                    CreatedAt = at,
                }
            );
        }

        var lastAt = messages[^1].CreatedAt;
        db.SupportRequests.Add(
            new SupportRequest
            {
                OrderId = order.OrderId,
                UserId = order.UserId,
                Type = plan.Type,
                Subject = plan.Subject,
                Status = plan.Status,
                AssignedToUserId = assignee,
                SourcePaymentTransactionId = source?.PaymentTransactionId,
                DueAt = createdAt.AddHours(settings.SupportRequestDueHours),
                CreatedAt = createdAt,
                UpdatedAt = lastAt,
                LastMessageAt = lastAt,
                ResolvedAt = plan.Status == SupportRequestStatus.Resolved ? lastAt : null,
                Messages = messages,
            }
        );
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return 1;
    }

    private static int PickStaff(Dictionary<string, int> staff, int salt)
    {
        var order = new[] { SeedEmails.Employee, SeedEmails.ShiftLead, SeedEmails.Manager, SeedEmails.Admin }
            .Where(staff.ContainsKey)
            .ToArray();
        return staff[order[salt % order.Length]];
    }
}
