using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Cinema.Shared.Constants;
using Cinema.Shared.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class RoomRentalPaymentSeedGroup : ISeedGroup
{
    private const int GatewayIdBase = 15_000_000;

    private sealed record StagePlan(
        OrderStatus Status,
        PaymentMethod? Method = null,
        bool FailedAttemptFirst = false
    );

    private sealed record PaymentPlan(
        int Number,
        StagePlan? Deposit,
        StagePlan? Balance,
        bool WithShowtime,
        bool WithRevenue
    );

    private static readonly PaymentPlan[] Plans =
    [
        new(
            1,
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            true,
            true
        ),
        new(
            2,
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            true,
            true
        ),
        new(
            3,
            new(OrderStatus.Confirmed, PaymentMethod.VNPay),
            new(OrderStatus.Confirmed, PaymentMethod.Momo),
            true,
            true
        ),
        new(
            4,
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            new(OrderStatus.Confirmed, PaymentMethod.VNPay),
            true,
            false
        ),
        new(
            5,
            new(OrderStatus.Confirmed, PaymentMethod.VNPay, FailedAttemptFirst: true),
            new(OrderStatus.Pending),
            true,
            false
        ),
        new(
            6,
            new(OrderStatus.Confirmed, PaymentMethod.BankTransfer),
            null,
            true,
            false
        ),
        new(7, new(OrderStatus.Pending), null, false, false),
        new(
            13,
            new(OrderStatus.Cancelled, PaymentMethod.BankTransfer),
            new(OrderStatus.Cancelled),
            false,
            false
        ),
    ];

    public string Name => "room-rental-payments";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        if (!context.SeedDemoScenarios)
            return;

        var db = context.Db;
        var now = DateTime.UtcNow;

        var requests = await db
            .RoomRentalRequests.AsNoTracking()
            .Where(r => r.RequestCode.StartsWith(RoomRentalRequestSeedGroup.CodePrefix))
            .ToListAsync(cancellationToken);
        if (requests.Count == 0)
            return;

        var requestIds = requests.Select(r => r.RoomRentalRequestId).ToList();
        var quotes = (
            await db
                .RoomRentalQuotes.AsNoTracking()
                .Where(q => requestIds.Contains(q.RoomRentalRequestId) && q.SentAt != null)
                .ToListAsync(cancellationToken)
        )
            .GroupBy(q => q.RoomRentalRequestId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(q => q.VersionNumber).First());

        var settings = await db
            .CinemaSettings.AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        var bufferMinutes = settings?.RoomBufferMinutes ?? CinemaSettings.DefaultRoomBufferMinutes;
        var adminId = await db
            .Users.AsNoTracking()
            .Where(u => u.Email == SeedEmails.Admin)
            .Select(u => (int?)u.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        var existingOrderRequestIds = (
            await db
                .Orders.AsNoTracking()
                .Where(o => o.RoomRentalRequestId != null && requestIds.Contains(o.RoomRentalRequestId.Value))
                .Select(o => o.RoomRentalRequestId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var existingShowtimeRequestIds = (
            await db
                .Showtimes.AsNoTracking()
                .Where(s => s.RoomRentalRequestId != null && requestIds.Contains(s.RoomRentalRequestId.Value))
                .Select(s => s.RoomRentalRequestId!.Value)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var existingEntryRequestIds = (
            await db
                .RoomRentalRevenueEntries.AsNoTracking()
                .Select(e => e.RoomRentalRequestId)
                .ToListAsync(cancellationToken)
        ).ToHashSet();

        int? placeholderMovieId = null;
        var ordersCreated = 0;
        var showtimesCreated = 0;
        var entriesCreated = 0;

        foreach (var plan in Plans)
        {
            var request = requests.FirstOrDefault(r =>
                r.RequestCode == RoomRentalRequestSeedGroup.CodeOf(plan.Number)
            );
            if (request is null || !quotes.TryGetValue(request.RoomRentalRequestId, out var quote))
                continue;

            var orders = new List<Order>();
            if (!existingOrderRequestIds.Contains(request.RoomRentalRequestId))
            {
                orders = BuildOrders(plan, request, quote, adminId, now);
                db.Orders.AddRange(orders);
                ordersCreated += orders.Count;
            }

            Showtime? showtime = null;
            if (plan.WithShowtime && !existingShowtimeRequestIds.Contains(request.RoomRentalRequestId))
            {
                placeholderMovieId ??= await EnsurePlaceholderMovieAsync(db, now, cancellationToken);
                var depositPaidAt = DepositPaidAt(quote, plan.Deposit!, now);
                showtime = await BuildShowtimeAsync(
                    db,
                    request,
                    quote,
                    placeholderMovieId.Value,
                    bufferMinutes,
                    depositPaidAt,
                    now,
                    cancellationToken
                );
                if (showtime is not null)
                {
                    db.Showtimes.Add(showtime);
                    showtimesCreated++;
                }
            }

            if (
                plan.WithRevenue
                && showtime is not null
                && !existingEntryRequestIds.Contains(request.RoomRentalRequestId)
            )
            {
                var total = orders
                    .Where(o => o.Status == OrderStatus.Confirmed)
                    .Sum(o => o.FinalAmount);
                if (total > 0m)
                {
                    var occurredAt = showtime.StartTime.AddMinutes(5);
                    db.RoomRentalRevenueEntries.Add(
                        new RoomRentalRevenueEntry
                        {
                            RoomRentalRequestId = request.RoomRentalRequestId,
                            Showtime = showtime,
                            BusinessDate = BusinessDay.Of(
                                showtime.StartTime,
                                settings?.OpeningTime,
                                settings?.ClosingTime
                            ),
                            Amount = total,
                            OccurredAt = occurredAt > now ? now : occurredAt,
                        }
                    );
                    entriesCreated++;
                }
            }
        }

        if (ordersCreated + showtimesCreated + entriesCreated == 0)
            return;

        await db.SaveChangesAsync(cancellationToken);
        context.Logger.LogInformation(
            "Seeded room rental payments: {Orders} orders, {Showtimes} private showtimes, {Entries} revenue entries.",
            ordersCreated,
            showtimesCreated,
            entriesCreated
        );
    }

    private static DateTime DepositPaidAt(RoomRentalQuote quote, StagePlan stage, DateTime now)
    {
        var created = DepositCreatedAt(quote);
        var paid = created.Add(PayDelay(stage.Method));
        return paid > now ? now.AddMinutes(-1) : paid;
    }

    private static DateTime DepositCreatedAt(RoomRentalQuote quote) =>
        quote.SentAt!.Value.AddHours(6);

    private static TimeSpan PayDelay(PaymentMethod? method) =>
        method == PaymentMethod.BankTransfer ? TimeSpan.FromHours(20) : TimeSpan.FromMinutes(3);

    private static List<Order> BuildOrders(
        PaymentPlan plan,
        RoomRentalRequest request,
        RoomRentalQuote quote,
        int? adminId,
        DateTime now
    )
    {
        var orders = new List<Order>();
        var depositCreated = DepositCreatedAt(quote);
        var depositPaid = plan.Deposit is { } d ? DepositPaidAt(quote, d, now) : depositCreated;

        if (plan.Deposit is { } deposit)
            orders.Add(
                BuildOrder(
                    plan.Number,
                    RoomRentalPaymentStage.Deposit,
                    deposit,
                    request,
                    quote.DepositAmount,
                    depositCreated,
                    quote.StartAt,
                    depositPaid,
                    quote.BalanceDueAt,
                    adminId,
                    now
                )
            );

        if (plan.Balance is { } balance)
        {
            var balanceCreated = depositPaid.AddHours(12);
            var balancePaid = balanceCreated.Add(PayDelay(balance.Method));
            if (balancePaid > now)
                balancePaid = now.AddMinutes(-1);
            orders.Add(
                BuildOrder(
                    plan.Number,
                    RoomRentalPaymentStage.Balance,
                    balance,
                    request,
                    quote.Total - quote.DepositAmount,
                    balanceCreated,
                    quote.BalanceDueAt,
                    balancePaid,
                    quote.BalanceDueAt,
                    adminId,
                    now
                )
            );
        }

        return orders;
    }

    private static Order BuildOrder(
        int number,
        RoomRentalPaymentStage stage,
        StagePlan plan,
        RoomRentalRequest request,
        decimal amount,
        DateTime createdAt,
        DateTime expiresAt,
        DateTime paidAt,
        DateTime balanceDueAt,
        int? adminId,
        DateTime now
    )
    {
        var isDeposit = stage == RoomRentalPaymentStage.Deposit;
        var code = $"DEMORR{number:D2}{(isDeposit ? "D" : "B")}";
        var customer = string.IsNullOrWhiteSpace(request.OrganizationName)
            ? request.FullName
            : request.OrganizationName;

        var order = new Order
        {
            OrderCode = code,
            Type = OrderType.RoomRental,
            Channel = SalesChannel.Online,
            CustomerName = customer.Length <= FieldLengths.FullName
                ? customer
                : customer[..FieldLengths.FullName],
            CustomerPhone = request.ContactPhone,
            Status = OrderStatus.Pending,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            RoomRentalRequestId = request.RoomRentalRequestId,
            RoomRentalPaymentStage = stage,
        };
        order.Lines.Add(
            new OrderLine
            {
                LineType = OrderLineType.Fee,
                Description = string.Format(
                    isDeposit
                        ? Messages.RoomRental_DepositLineDescription
                        : Messages.RoomRental_BalanceLineDescription,
                    request.RequestCode
                ),
                Quantity = 1,
                UnitListPrice = amount,
                LockedUnitPrice = amount,
            }
        );
        OrderPricing.ApplyTotals(order);

        if (plan.Method is { } method)
        {
            var gatewayBase = GatewayIdBase + number * 10 + (isDeposit ? 0 : 5);
            if (plan.FailedAttemptFirst)
                OrderSeedKit.AddFailedGatewayCharge(
                    order,
                    method,
                    amount,
                    paidAt.AddMinutes(-10),
                    index: 9
                );

            if (method == PaymentMethod.BankTransfer)
            {
                var unix = new DateTimeOffset(
                    DateTime.SpecifyKind(paidAt, DateTimeKind.Utc)
                ).ToUnixTimeSeconds();
                order.PaymentTransactions.Add(
                    new PaymentTransaction
                    {
                        Type = PaymentTransactionType.Charge,
                        Method = PaymentMethod.BankTransfer,
                        Amount = amount,
                        TransactionCode = $"{code}{unix}T{number:D2}",
                        Status = PaymentStatus.Success,
                        CreatedAt = paidAt,
                        CompletedAt = paidAt,
                        PerformedByUserId = adminId,
                        Note = $"FT{paidAt:yyMMdd}{number:D2}{(isDeposit ? 1 : 2)} - {request.RequestCode}",
                    }
                );
            }
            else
            {
                var charge = OrderSeedKit.AddGatewayCharge(order, method, amount, paidAt);
                charge.GatewayTransactionId = gatewayBase.ToString();
            }
        }

        switch (plan.Status)
        {
            case OrderStatus.Confirmed:
                order.Status = OrderStatus.Confirmed;
                break;
            case OrderStatus.Cancelled:
                var cancelledAt = balanceDueAt.AddMinutes(30);
                OrderSeedKit.MarkCancelled(
                    order,
                    CancelReason.Other,
                    CancelledBy.System,
                    cancelledAt > now ? now.AddHours(-1) : cancelledAt
                );
                break;
        }

        return order;
    }

    private static async Task<int> EnsurePlaceholderMovieAsync(
        AppDbContext db,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var title = Messages.RoomRental_CustomContentMovieTitle;
        var existing = await db
            .Movies.Where(m => m.Title == title && m.Status == MovieStatus.Ended)
            .Select(m => (int?)m.MovieId)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is { } id)
            return id;

        var movie = new Movie
        {
            Title = title,
            DurationMinutes = 120,
            Status = MovieStatus.Ended,
            CreatedAt = now,
        };
        db.Movies.Add(movie);
        await db.SaveChangesAsync(cancellationToken);
        return movie.MovieId;
    }

    private static async Task<Showtime?> BuildShowtimeAsync(
        AppDbContext db,
        RoomRentalRequest request,
        RoomRentalQuote quote,
        int placeholderMovieId,
        int bufferMinutes,
        DateTime createdAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var seats = await db
            .Seats.AsNoTracking()
            .Where(s => s.RoomId == quote.RoomId && s.IsActive && !s.IsAisle)
            .OrderBy(s => s.SeatId)
            .ToListAsync(cancellationToken);
        if (seats.Count == 0)
            return null;

        var movieId = request.MovieId is { } requested
            && await db.Movies.AnyAsync(m => m.MovieId == requested, cancellationToken)
                ? requested
                : placeholderMovieId;

        string? contentTitle = null;
        if (request.BringsOwnContent && !string.IsNullOrWhiteSpace(request.ContentNote))
        {
            var title = request.ContentNote.Trim();
            contentTitle = title.Length <= FieldLengths.MovieTitle
                ? title
                : title[..FieldLengths.MovieTitle];
        }

        var endTime = quote.StartAt.AddMinutes(quote.DurationMinutes + bufferMinutes);
        var reason = string.Format(Messages.RoomRental_ShowtimeSeatBlockReason, request.RequestCode);

        var showtime = new Showtime
        {
            MovieId = movieId,
            RoomId = quote.RoomId,
            StartTime = quote.StartAt,
            EndTime = endTime,
            BasePrice = 0m,
            Status = endTime < now ? ShowtimeStatus.Completed : ShowtimeStatus.Scheduled,
            Kind = ShowtimeKind.Private,
            RoomRentalRequestId = request.RoomRentalRequestId,
            ContentTitle = contentTitle,
            CreatedAt = createdAt,
        };

        foreach (var seat in seats)
        {
            var showtimeSeat = new ShowtimeSeat
            {
                SeatId = seat.SeatId,
                Status = ShowtimeSeatStatus.Blocked,
                Price = 0m,
            };
            showtimeSeat.SeatBlock = new SeatBlock
            {
                Showtime = showtime,
                Type = SeatBlockType.RoomRental,
                Reason = reason,
                CreatedAt = createdAt,
            };
            showtime.ShowtimeSeats.Add(showtimeSeat);
        }

        return showtime;
    }
}
