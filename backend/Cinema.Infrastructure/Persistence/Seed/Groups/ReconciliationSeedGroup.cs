using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ReconciliationSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260401;
    private const int RecentDays = 7;

    private static readonly PaymentMethod[] GatewayMethods =
    [
        PaymentMethod.VNPay,
        PaymentMethod.Momo,
        PaymentMethod.Stripe,
    ];

    private static readonly ReconciliationGateway[] Gateways =
    [
        ReconciliationGateway.VNPay,
        ReconciliationGateway.Momo,
        ReconciliationGateway.Stripe,
    ];

    private static readonly decimal[] ExternalAmounts = [90_000m, 120_000m, 150_000m, 180_000m, 240_000m];
    private static readonly decimal[] AmountDeltas = [10_000m, -10_000m, 5_000m, -20_000m, 1_000m];

    public string Name => "reconciliation";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        if (await db.ReconciliationSessions.AnyAsync(cancellationToken))
            return;

        var cinema = await db.CinemaSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var opening = cinema?.OpeningTime;
        var closing = cinema?.ClosingTime;
        var now = DateTime.UtcNow;
        var today = BusinessDay.Of(now, opening, closing);

        var emails = new[] { SeedEmails.Admin, SeedEmails.Manager, SeedEmails.Employee };
        var staffRows = await db
            .Users.AsNoTracking()
            .Where(u => u.IsActive && emails.Contains(u.Email))
            .Select(u => new { u.UserId, u.Email })
            .ToListAsync(cancellationToken);
        var adminId = staffRows.FirstOrDefault(u => u.Email == SeedEmails.Admin)?.UserId;
        if (adminId is null)
            return;

        var staffIds = staffRows.OrderBy(u => u.UserId).Select(u => u.UserId).ToList();

        var transactionRows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Status == PaymentStatus.Success
                && t.CompletedAt != null
                && t.CompletedAt < now
                && GatewayMethods.Contains(t.Method)
            )
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.OrderId,
                t.Method,
                t.Type,
                t.Amount,
                t.GatewayFee,
                t.TransactionCode,
                t.GatewayTransactionId,
                t.CompletedAt,
                OrderStatus = t.Order.Status,
            })
            .ToListAsync(cancellationToken);
        var rows = transactionRows
            .Select(t => new GatewayTx(
                t.PaymentTransactionId,
                t.OrderId,
                t.Method,
                t.Type,
                t.Amount,
                t.GatewayFee,
                t.TransactionCode,
                t.GatewayTransactionId,
                t.CompletedAt!.Value,
                t.OrderStatus
            ))
            .ToList();
        if (rows.Count == 0)
        {
            context.Logger.LogWarning("Skip seeding reconciliation: no successful gateway transactions.");
            return;
        }

        var cancelledOrderIds = rows
            .Where(r =>
                r.Type == PaymentTransactionType.Charge
                && r.OrderStatus is OrderStatus.Cancelled or OrderStatus.Expired
            )
            .Select(r => r.OrderId)
            .Distinct()
            .ToList();
        var netByOrder = cancelledOrderIds.Count == 0
            ? new Dictionary<int, decimal>()
            : await db
                .PaymentTransactions.AsNoTracking()
                .Where(t => cancelledOrderIds.Contains(t.OrderId) && t.Status == PaymentStatus.Success)
                .GroupBy(t => t.OrderId)
                .Select(g => new
                {
                    OrderId = g.Key,
                    Net = g.Sum(t => t.Type == PaymentTransactionType.Charge ? t.Amount : -t.Amount),
                })
                .ToDictionaryAsync(x => x.OrderId, x => x.Net, cancellationToken);
        var unconfirmed = rows
            .Where(r =>
                r.Type == PaymentTransactionType.Charge
                && r.OrderStatus switch
                {
                    OrderStatus.Pending => true,
                    OrderStatus.Cancelled or OrderStatus.Expired => netByOrder.GetValueOrDefault(r.OrderId) > 0m,
                    _ => false,
                }
            )
            .Select(r => r.Id)
            .ToHashSet();

        var failedRows = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t =>
                t.Status == PaymentStatus.Failed
                && t.Type == PaymentTransactionType.Charge
                && GatewayMethods.Contains(t.Method)
                && t.Order.Status != OrderStatus.Pending
                && !t.Order.PaymentTransactions.Any(p => p.Status == PaymentStatus.Success)
            )
            .Select(t => new
            {
                t.PaymentTransactionId,
                t.Method,
                t.Amount,
                t.TransactionCode,
                t.CreatedAt,
            })
            .ToListAsync(cancellationToken);
        var failed = failedRows
            .Select(t => new FailedTx(t.PaymentTransactionId, t.Method, t.Amount, t.TransactionCode, t.CreatedAt))
            .ToList();

        var input = new SeedInput(
            rows,
            failed,
            unconfirmed,
            opening,
            closing,
            now,
            adminId.Value,
            staffIds
        );

        var firstDay = rows.Min(r => BusinessDay.Of(r.CompletedAt, opening, closing));
        var recentFrom = today.AddDays(-RecentDays) < firstDay ? firstDay : today.AddDays(-RecentDays);
        var recentTo = today.AddDays(-1);
        var oldTo = recentFrom.AddDays(-1);

        var sessions = new List<ReconciliationSession>();
        var index = 0;
        foreach (var gateway in Gateways)
        {
            if (firstDay <= oldTo)
            {
                var old = BuildCompleted(input, gateway, firstDay, oldTo, false, index++);
                if (old is not null)
                    sessions.Add(old);
            }

            if (recentFrom <= recentTo)
            {
                var recent = BuildCompleted(input, gateway, recentFrom, recentTo, true, index++);
                if (recent is not null)
                    sessions.Add(recent);
            }
        }

        sessions.Add(BuildFailed(input, today.AddDays(-3), recentTo));
        sessions.Add(BuildRunning(input, recentTo));

        db.ReconciliationSessions.AddRange(sessions);
        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Sessions} reconciliation sessions with {Items} items.",
            sessions.Count,
            sessions.Sum(s => s.Items.Count)
        );
    }

    private static ReconciliationSession? BuildCompleted(
        SeedInput input,
        ReconciliationGateway gateway,
        DateOnly from,
        DateOnly to,
        bool recent,
        int index
    )
    {
        var method = ToMethod(gateway);
        var fromUtc = BusinessDay.StartUtc(from, input.Opening, input.Closing);
        var toUtc = BusinessDay.EndUtc(to, input.Opening, input.Closing);
        var random = new Random(RandomSeed + index);

        var inPeriod = input
            .Rows.Where(r => r.Method == method && r.CompletedAt >= fromUtc && r.CompletedAt < toUtc)
            .OrderBy(r => r.Id)
            .ToList();
        if (inPeriod.Count == 0)
            return null;

        var pool = Shuffle(inPeriod.Where(r => !input.Unconfirmed.Contains(r.Id)).ToList(), random);
        var failedPool = Shuffle(
            input.Failed.Where(f => f.Method == method && f.CreatedAt >= fromUtc && f.CreatedAt < toUtc).ToList(),
            random
        );

        GatewayTx? Pick(Func<GatewayTx, bool>? where = null)
        {
            var i = where is null ? (pool.Count > 0 ? 0 : -1) : pool.FindIndex(t => where(t));
            if (i < 0)
                return null;

            var tx = pool[i];
            pool.RemoveAt(i);
            return tx;
        }

        var drafts = new List<Draft>();
        var special = new HashSet<int>();
        var externalIndex = 0;
        var statusIndex = 0;

        foreach (var plan in PlansFor(gateway, recent))
        {
            switch (plan.Result)
            {
                case ReconciliationResult.MissingInSystem:
                    externalIndex++;
                    drafts.Add(ExternalDraft(input, gateway, from, to, externalIndex, random, plan));
                    break;
                case ReconciliationResult.MissingAtGateway:
                {
                    var tx = Pick();
                    if (tx is null)
                        break;

                    special.Add(tx.Id);
                    drafts.Add(
                        new Draft(
                            tx.GatewayTransactionId ?? tx.TransactionCode,
                            null,
                            0m,
                            null,
                            null,
                            tx.Id,
                            ReconciliationResult.MissingAtGateway,
                            false,
                            false,
                            plan
                        )
                    );
                    break;
                }
                case ReconciliationResult.AmountMismatch:
                {
                    var tx = Pick(t => t.Type == PaymentTransactionType.Charge);
                    if (tx is null)
                        break;

                    special.Add(tx.Id);
                    var delta = AmountDeltas[random.Next(AmountDeltas.Length)];
                    var amount = tx.Amount > Math.Abs(delta) ? tx.Amount + delta : tx.Amount + Math.Abs(delta);
                    drafts.Add(LineDraft(gateway, tx, ReconciliationResult.AmountMismatch, plan, amount, true));
                    break;
                }
                case ReconciliationResult.StatusMismatch:
                {
                    statusIndex++;
                    if (statusIndex % 2 == 0 && failedPool.Count > 0)
                    {
                        var f = failedPool[0];
                        failedPool.RemoveAt(0);
                        drafts.Add(
                            new Draft(
                                f.TransactionCode,
                                f.Amount,
                                0m,
                                SuccessStatus(gateway),
                                f.CreatedAt.AddMinutes(1),
                                f.Id,
                                ReconciliationResult.StatusMismatch,
                                true,
                                true,
                                plan
                            )
                        );
                        break;
                    }

                    var tx = Pick(t => t.Type == PaymentTransactionType.Charge);
                    if (tx is null)
                        break;

                    special.Add(tx.Id);
                    drafts.Add(LineDraft(gateway, tx, ReconciliationResult.StatusMismatch, plan, tx.Amount, false));
                    break;
                }
            }
        }

        var unconfirmedIndex = 0;
        foreach (var tx in inPeriod.Where(r => input.Unconfirmed.Contains(r.Id)))
        {
            special.Add(tx.Id);
            var plan = new Plan(
                ReconciliationResult.PaidAtGatewayOrderUnconfirmed,
                recent ? ReconciliationResolution.Open : ReconciliationResolution.Resolved,
                recent && unconfirmedIndex == 0
            );
            unconfirmedIndex++;
            drafts.Add(LineDraft(gateway, tx, ReconciliationResult.PaidAtGatewayOrderUnconfirmed, plan, tx.Amount, true));
        }

        foreach (var tx in inPeriod.Where(r => !special.Contains(r.Id)))
            drafts.Add(LineDraft(gateway, tx, ReconciliationResult.Matched, null, tx.Amount, true));

        var createdAt = BusinessDay.EndUtc(to, input.Opening, input.Closing).AddMinutes(random.Next(30, 300));
        var cap = input.Now.AddMinutes(-10);
        if (createdAt > cap)
            createdAt = cap;
        var completedAt = createdAt.AddSeconds(random.Next(8, 45));

        var isFile = gateway != ReconciliationGateway.Stripe;
        var session = new ReconciliationSession
        {
            Gateway = gateway,
            Source = isFile ? ReconciliationSource.File : ReconciliationSource.Api,
            FileName = isFile ? FileName(gateway, from, to) : null,
            FileHash = isFile ? Hash(gateway, from, to) : null,
            PeriodFrom = from,
            PeriodTo = to,
            Status = ReconciliationStatus.Completed,
            TotalRows = drafts.Count(d => d.InLine),
            GatewayTotalAmount = drafts.Where(d => d.InLine && d.Success).Sum(d => d.Amount ?? 0m),
            SystemTotalAmount = inPeriod.Sum(r => r.Amount),
            CreatedByUserId = input.AdminId,
            CreatedAt = createdAt,
            CompletedAt = completedAt,
        };

        foreach (var draft in drafts.OrderBy(d => d.TransactionId ?? int.MaxValue).ThenBy(d => d.Code, StringComparer.Ordinal))
            session.Items.Add(ToItem(input, gateway, draft, completedAt, random));

        session.MatchedCount = Count(session, ReconciliationResult.Matched);
        session.MissingInSystemCount = Count(session, ReconciliationResult.MissingInSystem);
        session.MissingAtGatewayCount = Count(session, ReconciliationResult.MissingAtGateway);
        session.AmountMismatchCount = Count(session, ReconciliationResult.AmountMismatch);
        session.StatusMismatchCount = Count(session, ReconciliationResult.StatusMismatch);
        session.PaidAtGatewayOrderUnconfirmedCount = Count(
            session,
            ReconciliationResult.PaidAtGatewayOrderUnconfirmed
        );
        return session;
    }

    private static ReconciliationSession BuildFailed(SeedInput input, DateOnly from, DateOnly to)
    {
        var createdAt = BusinessDay.EndUtc(to, input.Opening, input.Closing).AddMinutes(45);
        var cap = input.Now.AddMinutes(-30);
        if (createdAt > cap)
            createdAt = cap;

        return new ReconciliationSession
        {
            Gateway = ReconciliationGateway.Momo,
            Source = ReconciliationSource.File,
            FileName = FileName(ReconciliationGateway.Momo, from, to),
            FileHash = Hash(ReconciliationGateway.Momo, from, to, "failed"),
            PeriodFrom = from,
            PeriodTo = to,
            Status = ReconciliationStatus.Failed,
            ErrorMessage = Messages.Invalid_Reconciliation_Line,
            CreatedByUserId = input.AdminId,
            CreatedAt = createdAt,
            CompletedAt = createdAt.AddSeconds(6),
        };
    }

    private static ReconciliationSession BuildRunning(SeedInput input, DateOnly day) =>
        new()
        {
            Gateway = ReconciliationGateway.VNPay,
            Source = ReconciliationSource.File,
            FileName = FileName(ReconciliationGateway.VNPay, day, day),
            FileHash = Hash(ReconciliationGateway.VNPay, day, day, "running"),
            PeriodFrom = day,
            PeriodTo = day,
            Status = ReconciliationStatus.Running,
            CreatedByUserId = input.AdminId,
            CreatedAt = input.Now.AddMinutes(-3),
        };

    private static ReconciliationItem ToItem(
        SeedInput input,
        ReconciliationGateway gateway,
        Draft draft,
        DateTime sessionCompletedAt,
        Random random
    )
    {
        var item = new ReconciliationItem
        {
            Gateway = gateway,
            GatewayTransactionCode = draft.Code,
            Amount = draft.Amount,
            GatewayFee = draft.Fee,
            GatewayStatus = draft.Status,
            GatewayTime = draft.Time,
            PaymentTransactionId = draft.TransactionId,
            Result = draft.Result,
        };
        if (draft.Plan is not { } plan)
            return item;

        item.Resolution = plan.Resolution;
        item.Note = NoteFor(draft.Result, plan.Resolution);
        if (plan.Assigned || plan.Resolution != ReconciliationResolution.Open)
            item.AssignedToUserId = input.StaffIds[random.Next(input.StaffIds.Count)];

        if (plan.Resolution != ReconciliationResolution.Open)
        {
            var resolvedAt = sessionCompletedAt.AddMinutes(random.Next(60, 2_000));
            var cap = input.Now.AddMinutes(-1);
            item.ResolvedAt = resolvedAt > cap ? cap : resolvedAt;
            item.ResolvedByUserId = item.AssignedToUserId ?? input.AdminId;
        }

        return item;
    }

    private static Draft ExternalDraft(
        SeedInput input,
        ReconciliationGateway gateway,
        DateOnly from,
        DateOnly to,
        int sequence,
        Random random,
        Plan plan
    )
    {
        var dayCount = to.DayNumber - from.DayNumber + 1;
        var day = from.AddDays(random.Next(dayCount));
        var start = BusinessDay.StartUtc(day, input.Opening, input.Closing);
        var end = BusinessDay.EndUtc(day, input.Opening, input.Closing).AddMinutes(-1);
        var time = start.AddMinutes(random.Next(30, 780));
        if (time > end)
            time = end;
        if (time > input.Now.AddMinutes(-1))
            time = input.Now.AddMinutes(-1);

        var amount = ExternalAmounts[random.Next(ExternalAmounts.Length)];
        var code = gateway switch
        {
            ReconciliationGateway.Momo => $"MOMO-EXT-{sequence:D4}",
            ReconciliationGateway.Stripe => $"pi_ext_{sequence:D4}",
            _ => $"VNP-EXT-{sequence:D4}",
        };
        return new Draft(
            code,
            amount,
            OrderSeedVolume.GatewayFee(ToMethod(gateway), amount),
            SuccessStatus(gateway),
            time,
            null,
            ReconciliationResult.MissingInSystem,
            true,
            true,
            plan
        );
    }

    private static Draft LineDraft(
        ReconciliationGateway gateway,
        GatewayTx tx,
        ReconciliationResult result,
        Plan? plan,
        decimal amount,
        bool success
    ) =>
        new(
            gateway == ReconciliationGateway.Stripe ? tx.GatewayTransactionId ?? tx.TransactionCode : tx.TransactionCode,
            amount,
            tx.GatewayFee,
            success ? SuccessStatus(gateway) : FailureStatus(gateway),
            tx.CompletedAt,
            tx.Id,
            result,
            true,
            success,
            plan
        );

    private static IReadOnlyList<Plan> PlansFor(ReconciliationGateway gateway, bool recent)
    {
        var resolved = ReconciliationResolution.Resolved;
        var ignored = ReconciliationResolution.Ignored;
        var open = ReconciliationResolution.Open;

        return (gateway, recent) switch
        {
            (ReconciliationGateway.VNPay, false) =>
            [
                new(ReconciliationResult.AmountMismatch, resolved),
                new(ReconciliationResult.StatusMismatch, resolved),
                new(ReconciliationResult.MissingInSystem, ignored),
                new(ReconciliationResult.MissingAtGateway, resolved),
                new(ReconciliationResult.MissingInSystem, resolved),
            ],
            (ReconciliationGateway.VNPay, true) =>
            [
                new(ReconciliationResult.AmountMismatch, open, true),
                new(ReconciliationResult.StatusMismatch, open),
                new(ReconciliationResult.MissingInSystem, open, true),
                new(ReconciliationResult.MissingAtGateway, open),
            ],
            (ReconciliationGateway.Momo, false) =>
            [
                new(ReconciliationResult.AmountMismatch, resolved),
                new(ReconciliationResult.StatusMismatch, ignored),
                new(ReconciliationResult.MissingAtGateway, ignored),
                new(ReconciliationResult.MissingInSystem, resolved),
            ],
            (ReconciliationGateway.Momo, true) =>
            [
                new(ReconciliationResult.StatusMismatch, open, true),
                new(ReconciliationResult.StatusMismatch, open),
                new(ReconciliationResult.AmountMismatch, open),
                new(ReconciliationResult.MissingAtGateway, open, true),
                new(ReconciliationResult.MissingInSystem, ignored),
            ],
            (_, false) =>
            [
                new(ReconciliationResult.StatusMismatch, resolved),
                new(ReconciliationResult.AmountMismatch, ignored),
                new(ReconciliationResult.MissingAtGateway, resolved),
            ],
            _ =>
            [
                new(ReconciliationResult.AmountMismatch, open, true),
                new(ReconciliationResult.MissingAtGateway, open),
                new(ReconciliationResult.StatusMismatch, open),
                new(ReconciliationResult.MissingInSystem, open),
            ],
        };
    }

    private static string? NoteFor(ReconciliationResult result, ReconciliationResolution resolution) =>
        (result, resolution) switch
        {
            (ReconciliationResult.AmountMismatch, ReconciliationResolution.Resolved) =>
                "Số tiền trên sao kê lệch với hệ thống, đã đối chiếu chứng từ và điều chỉnh.",
            (ReconciliationResult.AmountMismatch, ReconciliationResolution.Ignored) =>
                "Chênh lệch nhỏ do làm tròn của cổng thanh toán, bỏ qua.",
            (ReconciliationResult.AmountMismatch, _) =>
                "Chờ đối chiếu lại số tiền với sao kê gốc của cổng thanh toán.",
            (ReconciliationResult.StatusMismatch, ReconciliationResolution.Resolved) =>
                "Đã xác nhận trạng thái giao dịch với cổng thanh toán.",
            (ReconciliationResult.StatusMismatch, ReconciliationResolution.Ignored) =>
                "Giao dịch thử nghiệm, không ảnh hưởng doanh thu.",
            (ReconciliationResult.StatusMismatch, _) =>
                "Trạng thái giao dịch lệch giữa hệ thống và cổng thanh toán, cần kiểm tra lại.",
            (ReconciliationResult.MissingInSystem, ReconciliationResolution.Resolved) =>
                "Giao dịch phát sinh ngoài hệ thống, đã ghi nhận thủ công.",
            (ReconciliationResult.MissingInSystem, ReconciliationResolution.Ignored) =>
                "Giao dịch không thuộc rạp, bỏ qua.",
            (ReconciliationResult.MissingInSystem, _) =>
                "Chưa tìm thấy giao dịch tương ứng trong hệ thống.",
            (ReconciliationResult.MissingAtGateway, ReconciliationResolution.Resolved) =>
                "Cổng thanh toán ghi nhận trễ, đã xác nhận lại.",
            (ReconciliationResult.MissingAtGateway, ReconciliationResolution.Ignored) =>
                "Giao dịch đã được cổng hủy, không cần xử lý thêm.",
            (ReconciliationResult.MissingAtGateway, _) =>
                "Sao kê chưa có giao dịch này, chờ cổng thanh toán phản hồi.",
            (ReconciliationResult.PaidAtGatewayOrderUnconfirmed, ReconciliationResolution.Resolved) =>
                "Đã kiểm tra với cổng thanh toán và chuyển yêu cầu sang bộ phận hỗ trợ xử lý.",
            (ReconciliationResult.PaidAtGatewayOrderUnconfirmed, _) =>
                "Khách đã thanh toán nhưng đơn chưa được xác nhận, cần xử lý hoàn tiền hoặc xác nhận đơn.",
            _ => null,
        };

    private static int Count(ReconciliationSession session, ReconciliationResult result) =>
        session.Items.Count(i => i.Result == result);

    private static string SuccessStatus(ReconciliationGateway gateway) =>
        gateway switch
        {
            ReconciliationGateway.Momo => "0",
            ReconciliationGateway.Stripe => "succeeded",
            _ => OrderSeedKit.VnPaySuccessCode,
        };

    private static string FailureStatus(ReconciliationGateway gateway) =>
        gateway switch
        {
            ReconciliationGateway.Momo => "1006",
            ReconciliationGateway.Stripe => "failed",
            _ => "24",
        };

    private static PaymentMethod ToMethod(ReconciliationGateway gateway) =>
        gateway switch
        {
            ReconciliationGateway.VNPay => PaymentMethod.VNPay,
            ReconciliationGateway.Momo => PaymentMethod.Momo,
            _ => PaymentMethod.Stripe,
        };

    private static string FileName(ReconciliationGateway gateway, DateOnly from, DateOnly to) =>
        $"{gateway.ToString().ToLowerInvariant()}-sao-ke-{from.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{to.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.csv";

    private static string Hash(
        ReconciliationGateway gateway,
        DateOnly from,
        DateOnly to,
        string salt = "completed"
    ) =>
        Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"seed|{gateway}|{from:O}|{to:O}|{salt}")))
            .ToLowerInvariant();

    private static List<T> Shuffle<T>(List<T> list, Random random)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        return list;
    }

    private sealed record GatewayTx(
        int Id,
        int OrderId,
        PaymentMethod Method,
        PaymentTransactionType Type,
        decimal Amount,
        decimal GatewayFee,
        string TransactionCode,
        string? GatewayTransactionId,
        DateTime CompletedAt,
        OrderStatus OrderStatus
    );

    private sealed record FailedTx(
        int Id,
        PaymentMethod Method,
        decimal Amount,
        string TransactionCode,
        DateTime CreatedAt
    );

    private sealed record SeedInput(
        List<GatewayTx> Rows,
        List<FailedTx> Failed,
        HashSet<int> Unconfirmed,
        TimeOnly? Opening,
        TimeOnly? Closing,
        DateTime Now,
        int AdminId,
        List<int> StaffIds
    );

    private sealed record Plan(
        ReconciliationResult Result,
        ReconciliationResolution Resolution,
        bool Assigned = false
    );

    private sealed record Draft(
        string Code,
        decimal? Amount,
        decimal Fee,
        string? Status,
        DateTime? Time,
        int? TransactionId,
        ReconciliationResult Result,
        bool InLine,
        bool Success,
        Plan? Plan
    );
}
