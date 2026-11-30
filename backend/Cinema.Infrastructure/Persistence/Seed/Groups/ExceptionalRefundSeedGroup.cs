using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ExceptionalRefundSeedGroup : ISeedGroup
{
    private const int RandomSeed = 20260403;
    private const int PoolSize = 300;
    private const int RefundCodeBase = 5000;
    private const decimal MinRefundable = 20_000m;
    private const decimal RoundingStep = 1_000m;
    private const decimal AboveThresholdExtra = 50_000m;
    private const int MinReviewMinutes = 20;
    private const int MaxReviewMinutes = 1_500;

    private enum Scope
    {
        Order,
        Line,
        AboveThreshold,
    }

    private sealed record Spec(
        ExceptionalRefundStatus Status,
        Scope Scope,
        string ProposerEmail,
        bool WithNote = true,
        bool ReuseLastOrder = false
    );

    private sealed class ChargeInfo
    {
        public required PaymentTransaction Charge { get; init; }
        public required decimal Remaining { get; set; }
    }

    private sealed class Pick
    {
        public required int OrderId { get; init; }
        public required ChargeInfo Charge { get; init; }
        public required List<OrderLine> Lines { get; init; }
        public required DateTime PaidAt { get; init; }
        public required decimal Remaining { get; set; }
    }

    private sealed class Plan
    {
        public required Spec Spec { get; init; }
        public required Pick Pick { get; init; }
        public required ExceptionalRefundProposal Proposal { get; init; }
        public OrderLine? Line { get; init; }
    }

    private static readonly Spec[] Specs =
    [
        new(ExceptionalRefundStatus.Pending, Scope.Order, SeedEmails.Employee),
        new(ExceptionalRefundStatus.Pending, Scope.Line, SeedEmails.Manager),
        new(ExceptionalRefundStatus.Pending, Scope.AboveThreshold, SeedEmails.Employee),
        new(ExceptionalRefundStatus.Approved, Scope.Line, SeedEmails.Employee),
        new(ExceptionalRefundStatus.Approved, Scope.Order, SeedEmails.ShiftLead, WithNote: false),
        new(ExceptionalRefundStatus.Approved, Scope.AboveThreshold, SeedEmails.Manager),
        new(ExceptionalRefundStatus.Rejected, Scope.Order, SeedEmails.Employee),
        new(ExceptionalRefundStatus.Rejected, Scope.AboveThreshold, SeedEmails.Manager),
        new(ExceptionalRefundStatus.Rejected, Scope.Line, SeedEmails.Employee),
        new(
            ExceptionalRefundStatus.Approved,
            Scope.Order,
            SeedEmails.Employee,
            ReuseLastOrder: true
        ),
    ];

    private static readonly string[] Reasons =
    [
        "Khách phản ánh phòng chiếu bị mất điều hòa trong suốt suất chiếu, đề nghị hoàn một phần.",
        "Combo bắp nước giao thiếu món so với đơn, khách không nhận bù tại quầy.",
        "Âm thanh phòng chiếu lỗi 20 phút đầu suất, nhiều khách cùng phản ánh.",
        "Khách đặt nhầm suất chiếu do hiển thị giờ sai trên ứng dụng, đã liên hệ trước giờ chiếu.",
        "Khách bị trừ tiền hai lần do lỗi mạng khi thanh toán, đã đối chiếu và xác nhận.",
        "Ghế khách đặt bị hỏng, không thể đổi ghế tương đương trong phòng.",
        "Khách phản ánh nhân viên phục vụ chậm, combo giao sau khi phim bắt đầu.",
        "Đề xuất hoàn thiện chí theo yêu cầu của quản lý ca sau sự cố máy chiếu.",
    ];

    private static readonly string[] ApproveNotes =
    [
        "Đã kiểm tra nhật ký sự cố của ca, đồng ý hoàn.",
        "Đối chiếu với phản ánh của khách và báo cáo ca, đồng ý hoàn theo đề xuất.",
        "Đã xác nhận với quản lý ca, hoàn một phần theo đúng số tiền đề xuất.",
    ];

    private static readonly string[] RejectNotes =
    [
        "Không có ghi nhận sự cố tại suất chiếu, không đủ cơ sở hoàn tiền ngoại lệ.",
        "Khách đã sử dụng đầy đủ dịch vụ, từ chối đề xuất.",
        "Số tiền đề xuất vượt mức thiệt hại thực tế, yêu cầu lập lại đề xuất.",
    ];

    public string Name => "exceptional-refunds";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        if (await db.ExceptionalRefundProposals.AnyAsync(cancellationToken))
            return;

        var emails = new[]
        {
            SeedEmails.Admin,
            SeedEmails.Manager,
            SeedEmails.Employee,
            SeedEmails.ShiftLead,
        };
        var users = await db
            .Users.AsNoTracking()
            .Where(u => emails.Contains(u.Email))
            .Select(u => new { u.UserId, u.Email })
            .ToDictionaryAsync(u => u.Email, u => u.UserId, cancellationToken);
        if (!users.TryGetValue(SeedEmails.Admin, out var adminId))
            return;

        var fallbackProposerId = users
            .Where(u => u.Key != SeedEmails.Admin)
            .Select(u => (int?)u.Value)
            .FirstOrDefault();
        if (fallbackProposerId is null)
            return;

        var threshold =
            await db
                .CinemaSettings.AsNoTracking()
                .Select(s => (decimal?)s.ExceptionalRefundApprovalThreshold)
                .FirstOrDefaultAsync(cancellationToken)
            ?? CinemaSettings.DefaultExceptionalRefundApprovalThreshold;

        var now = DateTime.UtcNow;
        var random = new Random(RandomSeed);
        var pool = await LoadPoolAsync(db, now, random, cancellationToken);
        if (pool.Count == 0)
            return;

        var plans = BuildPlans(pool, users, fallbackProposerId.Value, adminId, threshold, now, random);
        if (plans.Count == 0)
            return;

        db.ExceptionalRefundProposals.AddRange(plans.Select(p => p.Proposal));
        await db.SaveChangesAsync(cancellationToken);

        var refunds = 0;
        foreach (var plan in plans.Where(p => p.Spec.Status == ExceptionalRefundStatus.Approved))
        {
            var proposal = plan.Proposal;
            var charge = plan.Pick.Charge.Charge;
            var completedAt = proposal.ReviewedAt!.Value.AddSeconds(random.Next(5, 40));
            db.PaymentTransactions.Add(
                new PaymentTransaction
                {
                    OrderId = proposal.OrderId,
                    Type = PaymentTransactionType.Refund,
                    Method = charge.Method,
                    Amount = proposal.Amount,
                    TransactionCode =
                        $"{charge.TransactionCode}R{RefundCodeBase + proposal.ExceptionalRefundProposalId:D4}",
                    GatewayTransactionId = charge.GatewayTransactionId is null
                        ? null
                        : $"RF{charge.GatewayTransactionId}X{proposal.ExceptionalRefundProposalId}",
                    Status = PaymentStatus.Success,
                    CreatedAt = proposal.ReviewedAt.Value,
                    CompletedAt = completedAt,
                    PerformedByUserId = adminId,
                    OriginalTransactionId = charge.PaymentTransactionId,
                    Note = string.Format(
                        Messages.Refund_ExceptionalDescription,
                        proposal.ExceptionalRefundProposalId
                    ),
                }
            );

            if (plan.Line is { } line)
                line.RefundedAmount += proposal.Amount;
            refunds++;
        }

        await db.SaveChangesAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded {Count} exceptional refund proposals (pending {Pending}, approved {Approved}, rejected {Rejected}), {Refunds} refund transactions.",
            plans.Count,
            plans.Count(p => p.Spec.Status == ExceptionalRefundStatus.Pending),
            plans.Count(p => p.Spec.Status == ExceptionalRefundStatus.Approved),
            plans.Count(p => p.Spec.Status == ExceptionalRefundStatus.Rejected),
            refunds
        );
    }

    private static async Task<List<Pick>> LoadPoolAsync(
        AppDbContext db,
        DateTime now,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var cutoff = now.AddHours(-12);
        var orderIds = await db
            .Orders.AsNoTracking()
            .Where(o =>
                o.Status == OrderStatus.Confirmed
                && o.CounterShiftId == null
                && o.OriginalOrderId == null
                && !db.OrderExchanges.Any(e => e.OrderId == o.OrderId)
                && o.Lines.Any()
                && o.Lines.All(l =>
                    l.LineType == OrderLineType.Ticket || l.LineType == OrderLineType.Combo
                )
                && o.PaymentTransactions.Any(t =>
                    t.Type == PaymentTransactionType.Charge
                    && t.Status == PaymentStatus.Success
                    && t.CompletedAt != null
                    && t.CompletedAt <= cutoff
                    && (
                        t.Method == PaymentMethod.VNPay
                        || t.Method == PaymentMethod.Momo
                        || t.Method == PaymentMethod.Stripe
                    )
                )
            )
            .OrderBy(o => o.OrderId)
            .Select(o => o.OrderId)
            .ToListAsync(cancellationToken);
        if (orderIds.Count == 0)
            return [];

        var chosen = orderIds.OrderBy(_ => random.Next()).Take(PoolSize).ToList();
        var transactions = await db
            .PaymentTransactions.AsNoTracking()
            .Where(t => chosen.Contains(t.OrderId))
            .ToListAsync(cancellationToken);
        var lines = await db
            .OrderLines.Where(l => chosen.Contains(l.OrderId))
            .ToListAsync(cancellationToken);
        var linesByOrder = lines.GroupBy(l => l.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        var pool = new List<Pick>();
        foreach (var orderId in chosen)
        {
            if (!linesByOrder.TryGetValue(orderId, out var orderLines))
                continue;

            var orderTransactions = transactions.Where(t => t.OrderId == orderId).ToList();
            var openRefunds = orderTransactions
                .Where(t =>
                    t.Type == PaymentTransactionType.Refund
                    && (t.Status == PaymentStatus.Success || t.Status == PaymentStatus.Pending)
                )
                .ToList();
            var unmatched = openRefunds
                .Where(t => t.OriginalTransactionId is null)
                .Sum(t => t.Amount);

            var charges = orderTransactions
                .Where(t =>
                    t.Type == PaymentTransactionType.Charge
                    && t.Status == PaymentStatus.Success
                    && t.CompletedAt != null
                    && t.CompletedAt <= cutoff
                    && !t.NeedsManualRefund
                    && (
                        t.Method == PaymentMethod.VNPay
                        || t.Method == PaymentMethod.Momo
                        || t.Method == PaymentMethod.Stripe
                    )
                )
                .Select(t => new ChargeInfo
                {
                    Charge = t,
                    Remaining =
                        t.Amount
                        - openRefunds
                            .Where(r => r.OriginalTransactionId == t.PaymentTransactionId)
                            .Sum(r => r.Amount),
                })
                .OrderByDescending(c => c.Remaining)
                .FirstOrDefault();
            if (charges is null)
                continue;

            var lineRefundable = orderLines.Sum(l => Math.Max(l.PaidAmount - l.RefundedAmount, 0m));
            var remaining = Math.Min(charges.Remaining - unmatched, lineRefundable);
            if (remaining < MinRefundable)
                continue;

            pool.Add(
                new Pick
                {
                    OrderId = orderId,
                    Charge = charges,
                    Lines = orderLines,
                    PaidAt = charges.Charge.CompletedAt!.Value,
                    Remaining = remaining,
                }
            );
        }

        return pool;
    }

    private static List<Plan> BuildPlans(
        List<Pick> pool,
        IReadOnlyDictionary<string, int> users,
        int fallbackProposerId,
        int adminId,
        decimal threshold,
        DateTime now,
        Random random
    )
    {
        var used = new HashSet<int>();
        var assigned = new Pick?[Specs.Length];

        for (var i = 0; i < Specs.Length; i++)
        {
            if (Specs[i].Scope != Scope.AboveThreshold)
                continue;

            assigned[i] = pool
                .Where(p => !used.Contains(p.OrderId) && p.Remaining > threshold)
                .OrderByDescending(p => p.Remaining)
                .FirstOrDefault();
            if (assigned[i] is { } big)
                used.Add(big.OrderId);
        }

        for (var i = 0; i < Specs.Length; i++)
        {
            var spec = Specs[i];
            if (spec.Scope == Scope.AboveThreshold)
                continue;

            if (spec.ReuseLastOrder)
            {
                assigned[i] = i > 0 ? assigned[i - 1] : null;
                continue;
            }

            assigned[i] = pool
                .Where(p =>
                    !used.Contains(p.OrderId)
                    && (spec.Scope != Scope.Line || PickLine(p) is not null)
                )
                .OrderBy(p => p.Remaining > threshold ? 1 : 0)
                .ThenBy(_ => random.Next())
                .FirstOrDefault();
            if (assigned[i] is { } pick)
                used.Add(pick.OrderId);
        }

        var plans = new List<Plan>();
        for (var i = 0; i < Specs.Length; i++)
        {
            var spec = Specs[i];
            var pick = assigned[i];
            if (pick is null)
                continue;

            var line = spec.Scope == Scope.Line ? PickLine(pick) : null;
            var amount = ComputeAmount(spec.Scope, pick, line, threshold);
            if (amount <= 0m)
                continue;

            var proposedBy = users.GetValueOrDefault(spec.ProposerEmail, fallbackProposerId);
            var span = Math.Max((now.AddHours(-6) - pick.PaidAt.AddHours(2)).TotalMinutes, 1d);
            var proposedAt = pick.PaidAt.AddHours(2).AddMinutes(random.NextDouble() * span);
            if (spec.ReuseLastOrder && plans.Count > 0)
            {
                var previousReviewed = plans[^1].Proposal.ReviewedAt ?? plans[^1].Proposal.ProposedAt;
                var minimum = previousReviewed.AddHours(1);
                if (minimum >= now.AddHours(-3))
                    continue;
                if (proposedAt < minimum)
                    proposedAt = minimum.AddMinutes(random.Next(10, 60));
            }

            var proposal = new ExceptionalRefundProposal
            {
                OrderId = pick.OrderId,
                OrderLineId = line?.OrderLineId,
                Amount = amount,
                Reason = Reasons[(i + random.Next(Reasons.Length)) % Reasons.Length],
                Status = spec.Status,
                RequiresAdminApproval = amount > threshold,
                ApprovalThreshold = threshold,
                ProposedByUserId = proposedBy,
                ProposedAt = proposedAt,
            };

            if (spec.Status != ExceptionalRefundStatus.Pending)
            {
                var maxMinutes = Math.Min(MaxReviewMinutes, (now - proposedAt).TotalMinutes - 5d);
                var delay = Math.Max(
                    Math.Min(random.Next(MinReviewMinutes, MaxReviewMinutes), maxMinutes),
                    1d
                );
                proposal.ReviewedByUserId = adminId;
                proposal.ReviewedAt = proposedAt.AddMinutes(delay);
                proposal.ReviewNote = spec.Status switch
                {
                    ExceptionalRefundStatus.Rejected => RejectNotes[random.Next(RejectNotes.Length)],
                    _ when spec.WithNote || proposal.RequiresAdminApproval => ApproveNotes[
                        random.Next(ApproveNotes.Length)
                    ],
                    _ => null,
                };
            }

            if (spec.Status != ExceptionalRefundStatus.Rejected)
                pick.Remaining -= amount;
            if (spec.Status == ExceptionalRefundStatus.Approved)
                pick.Charge.Remaining -= amount;
            plans.Add(
                new Plan
                {
                    Spec = spec,
                    Pick = pick,
                    Proposal = proposal,
                    Line = line,
                }
            );
        }

        return plans;
    }

    private static OrderLine? PickLine(Pick pick) =>
        pick
            .Lines.Where(l => l.PaidAmount - l.RefundedAmount >= MinRefundable)
            .OrderBy(l => l.LineType == OrderLineType.Combo ? 0 : 1)
            .ThenBy(l => l.OrderLineId)
            .FirstOrDefault();

    private static decimal ComputeAmount(Scope scope, Pick pick, OrderLine? line, decimal threshold)
    {
        switch (scope)
        {
            case Scope.AboveThreshold:
                return Math.Min(pick.Remaining, threshold + AboveThresholdExtra);
            case Scope.Line when line is not null:
            {
                var limit = Math.Min(line.PaidAmount - line.RefundedAmount, pick.Remaining);
                return Math.Max(RoundDown(Math.Min(limit * 0.5m, threshold)), RoundingStep);
            }
            default:
                return Math.Max(
                    RoundDown(Math.Min(pick.Remaining * 0.4m, threshold)),
                    RoundingStep
                );
        }
    }

    private static decimal RoundDown(decimal value) =>
        Math.Floor(value / RoundingStep) * RoundingStep;
}
