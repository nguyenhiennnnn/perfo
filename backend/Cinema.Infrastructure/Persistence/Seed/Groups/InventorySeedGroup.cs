using Cinema.Application.Utils;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Shared.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed partial class InventorySeedGroup : ISeedGroup
{
    private const string SupplierFarm = "Công ty TNHH Nông sản Việt Hưng";
    private const string SupplierSpice = "Công ty CP Thực phẩm Gia Vị Sài Gòn";
    private const string SupplierPackaging = "Công ty TNHH Bao bì Tân Phát";
    private const string SupplierDistribution = "Công ty CP Phân phối Hải Âu";

    private sealed record ItemSeed(
        string Code,
        string Name,
        string Unit,
        decimal UnitCost,
        decimal Threshold,
        string Supplier,
        bool LowStock = false
    );

    private sealed record RecipeLineSeed(string Code, decimal Quantity);

    private sealed record WasteSeed(
        int DaysAgo,
        WasteReason Reason,
        string Note,
        (string Code, decimal Quantity)[] Lines
    );

    private sealed record StocktakeSeed(
        int DaysAgo,
        string Note,
        string[]? Codes,
        Dictionary<string, decimal> Deltas
    );

    private sealed record RestockSeed(
        int DaysAgo,
        string Supplier,
        decimal CostFactor,
        string Note,
        string[] Codes
    );

    private sealed class Move
    {
        public required DateTime At { get; init; }
        public required string Code { get; init; }
        public required StockMovementType Type { get; init; }
        public decimal Change { get; set; }
        public decimal? ReceiptCost { get; init; }
        public string? RefType { get; init; }
        public int? RefId { get; init; }
        public Func<int?>? ResolveRefId { get; init; }
        public string? Reason { get; init; }
        public int? Actor { get; init; }
        public StocktakeSheetLine? Count { get; init; }
        public decimal CountDelta { get; init; }
        public Action<decimal, decimal>? OnPosted { get; init; }
    }

    private static readonly ItemSeed[] Items =
    [
        new("BAP-HAT", "Bắp hạt", "kg", 38_000m, 10m, SupplierFarm),
        new("DAU-AN", "Dầu nấu bắp", "lít", 52_000m, 8m, SupplierFarm),
        new("MUOI", "Muối tinh", "kg", 9_000m, 2m, SupplierFarm),
        new("DUONG-CARAMEL", "Đường caramel", "kg", 45_000m, 5m, SupplierFarm),
        new("BOT-PHOMAI", "Bột phô mai", "kg", 160_000m, 3m, SupplierSpice, true),
        new("SIRO-NUOC-NGOT", "Siro nước ngọt", "lít", 72_000m, 20m, SupplierSpice),
        new("LY-L", "Ly nước size L", "cái", 1_800m, 300m, SupplierPackaging),
        new("HOP-BAP-L", "Hộp bắp size L", "cái", 2_500m, 300m, SupplierPackaging),
        new("ONG-HUT", "Ống hút", "cái", 250m, 500m, SupplierPackaging),
        new("KHAN-GIAY", "Khăn giấy", "gói", 12_000m, 50m, SupplierPackaging),
        new("SNACK-KHOAI", "Snack khoai tây", "gói", 9_000m, 80m, SupplierDistribution),
        new("NUOC-SUOI", "Nước suối", "chai", 4_500m, 60m, SupplierDistribution, true),
    ];

    private static readonly Dictionary<string, RecipeLineSeed[]> Recipes = new()
    {
        ["Combo Solo"] =
        [
            new("BAP-HAT", 0.08m),
            new("DAU-AN", 0.01m),
            new("MUOI", 0.002m),
            new("HOP-BAP-L", 1m),
            new("SIRO-NUOC-NGOT", 0.05m),
            new("LY-L", 1m),
            new("ONG-HUT", 1m),
        ],
        ["Combo Couple"] =
        [
            new("BAP-HAT", 0.08m),
            new("DAU-AN", 0.01m),
            new("MUOI", 0.002m),
            new("HOP-BAP-L", 1m),
            new("SIRO-NUOC-NGOT", 0.1m),
            new("LY-L", 2m),
            new("ONG-HUT", 2m),
        ],
        ["Combo Premium"] =
        [
            new("BAP-HAT", 0.08m),
            new("DAU-AN", 0.01m),
            new("BOT-PHOMAI", 0.02m),
            new("HOP-BAP-L", 1m),
            new("SIRO-NUOC-NGOT", 0.1m),
            new("LY-L", 2m),
            new("ONG-HUT", 2m),
            new("SNACK-KHOAI", 1m),
        ],
        ["Combo Gia Đình"] =
        [
            new("BAP-HAT", 0.16m),
            new("DAU-AN", 0.02m),
            new("MUOI", 0.004m),
            new("HOP-BAP-L", 2m),
            new("SIRO-NUOC-NGOT", 0.2m),
            new("LY-L", 4m),
            new("ONG-HUT", 4m),
            new("SNACK-KHOAI", 2m),
        ],
        ["Combo Caramel"] =
        [
            new("BAP-HAT", 0.08m),
            new("DUONG-CARAMEL", 0.03m),
            new("DAU-AN", 0.01m),
            new("HOP-BAP-L", 1m),
            new("SIRO-NUOC-NGOT", 0.1m),
            new("LY-L", 2m),
            new("ONG-HUT", 2m),
        ],
    };

    private static readonly WasteSeed[] Wastes =
    [
        new(
            25,
            WasteReason.Expired,
            "Nước suối và snack hết hạn sử dụng",
            [("NUOC-SUOI", 12m), ("SNACK-KHOAI", 6m)]
        ),
        new(
            18,
            WasteReason.Spilled,
            "Đổ siro và rơi vãi bắp khi pha chế",
            [("SIRO-NUOC-NGOT", 1.5m), ("BAP-HAT", 0.8m)]
        ),
        new(
            9,
            WasteReason.Damaged,
            "Ly và hộp bắp bị móp khi vận chuyển",
            [("LY-L", 25m), ("HOP-BAP-L", 18m)]
        ),
        new(
            4,
            WasteReason.Other,
            "Ống hút và khăn giấy ẩm mốc",
            [("ONG-HUT", 120m), ("KHAN-GIAY", 10m)]
        ),
        new(
            1,
            WasteReason.Expired,
            "Bột phô mai và nước suối quá hạn",
            [("BOT-PHOMAI", 0.3m), ("NUOC-SUOI", 8m)]
        ),
    ];

    private static readonly StocktakeSeed[] Stocktakes =
    [
        new(
            20,
            "Kiểm kê định kỳ cuối tháng",
            null,
            new()
            {
                ["BAP-HAT"] = -0.4m,
                ["SIRO-NUOC-NGOT"] = -0.5m,
                ["DAU-AN"] = 0.2m,
                ["ONG-HUT"] = -35m,
            }
        ),
        new(
            6,
            "Kiểm kê đột xuất quầy bắp nước",
            ["HOP-BAP-L", "LY-L", "SNACK-KHOAI", "DUONG-CARAMEL", "KHAN-GIAY", "MUOI"],
            new()
            {
                ["HOP-BAP-L"] = -6m,
                ["LY-L"] = -10m,
                ["SNACK-KHOAI"] = -2m,
                ["DUONG-CARAMEL"] = -0.15m,
            }
        ),
    ];

    private static readonly RestockSeed[] Restocks =
    [
        new(
            12,
            SupplierFarm,
            1.03m,
            "Nhập bổ sung nguyên liệu bắp",
            ["BAP-HAT", "DAU-AN", "MUOI", "DUONG-CARAMEL"]
        ),
        new(
            12,
            SupplierPackaging,
            1.03m,
            "Nhập bổ sung bao bì",
            ["LY-L", "HOP-BAP-L", "ONG-HUT", "KHAN-GIAY"]
        ),
        new(12, SupplierSpice, 1.03m, "Nhập bổ sung siro", ["SIRO-NUOC-NGOT"]),
        new(12, SupplierDistribution, 1.03m, "Nhập bổ sung snack", ["SNACK-KHOAI"]),
        new(3, SupplierPackaging, 1.05m, "Nhập gấp ly và hộp bắp", ["LY-L", "HOP-BAP-L"]),
    ];

    public string Name => "inventory";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var firstCode = Items[0].Code;
        if (
            await db
                .InventoryItems.IgnoreQueryFilters()
                .AnyAsync(i => i.Code == firstCode, cancellationToken)
        )
            return;

        var now = DateTime.UtcNow;
        var comboIds = (await db.Combos.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.First().ComboId);
        var emails = new[] { SeedEmails.Admin, SeedEmails.Manager, SeedEmails.ShiftLead };
        var users = (
            await db
                .Users.AsNoTracking()
                .Where(u => emails.Contains(u.Email))
                .Select(u => new { u.Email, u.UserId })
                .ToListAsync(cancellationToken)
        ).ToDictionary(u => u.Email, u => (int?)u.UserId);
        var admin = users.GetValueOrDefault(SeedEmails.Admin);
        var manager = users.GetValueOrDefault(SeedEmails.Manager) ?? admin;
        var shiftLead = users.GetValueOrDefault(SeedEmails.ShiftLead) ?? admin;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var byCode = Items.ToDictionary(
            s => s.Code,
            s => new InventoryItem
            {
                Code = s.Code,
                Name = s.Name,
                Unit = s.Unit,
                UnitCost = s.UnitCost,
                LowStockThreshold = s.Threshold,
                IsActive = true,
                CreatedAt = now.AddDays(-90),
            }
        );
        db.InventoryItems.AddRange(byCode.Values);

        var recipeByCombo = new Dictionary<int, RecipeLineSeed[]>();
        foreach (var (comboName, lines) in Recipes)
        {
            if (!comboIds.TryGetValue(comboName, out var comboId))
                continue;

            recipeByCombo[comboId] = lines;
            db.ComboRecipes.Add(
                new ComboRecipe
                {
                    ComboId = comboId,
                    CreatedAt = now.AddDays(-90),
                    Lines = lines
                        .Select(l => new ComboRecipeLine
                        {
                            InventoryItem = byCode[l.Code],
                            Quantity = l.Quantity,
                        })
                        .ToList(),
                }
            );
        }

        await db.SaveChangesAsync(cancellationToken);

        var moves = new List<Move>();
        var reservations = new List<InventoryReservation>();
        var lineCosts = new Dictionary<int, decimal>();
        var orderLines = new Dictionary<int, OrderLine>();
        var reserved = Items.ToDictionary(s => s.Code, _ => 0m);
        var demand = Items.ToDictionary(s => s.Code, _ => 0m);

        var recipeComboIds = recipeByCombo.Keys.ToList();
        if (recipeComboIds.Count > 0)
        {
            var lines = await db
                .OrderLines.Include(l => l.Order)
                .Where(l =>
                    l.LineType == OrderLineType.Combo
                    && l.ComboId != null
                    && recipeComboIds.Contains(l.ComboId.Value)
                )
                .ToListAsync(cancellationToken);
            var orderIds = lines.Select(l => l.OrderId).Distinct().ToList();
            var paid = (
                await db
                    .PaymentTransactions.AsNoTracking()
                    .Where(p =>
                        orderIds.Contains(p.OrderId)
                        && p.Type == PaymentTransactionType.Charge
                        && p.Status == PaymentStatus.Success
                    )
                    .Select(p => new
                    {
                        p.OrderId,
                        p.CreatedAt,
                        p.CompletedAt,
                    })
                    .ToListAsync(cancellationToken)
            )
                .GroupBy(p => p.OrderId)
                .ToDictionary(g => g.Key, g => g.Min(p => p.CompletedAt ?? p.CreatedAt));

            foreach (var line in lines)
            {
                var order = line.Order;
                var hasCharge = paid.TryGetValue(order.OrderId, out var chargeAt);
                var paidAt = Min(hasCharge ? chargeAt : order.CreatedAt, now);
                var cancelledAt = Min(
                    Max(order.CancelledAt ?? paidAt.AddMinutes(30), paidAt),
                    now
                );
                orderLines[line.OrderLineId] = line;

                foreach (var recipeLine in recipeByCombo[line.ComboId!.Value])
                {
                    var quantity = recipeLine.Quantity * line.Quantity;
                    var reservation = new InventoryReservation
                    {
                        OrderId = order.OrderId,
                        OrderLineId = line.OrderLineId,
                        InventoryItemId = byCode[recipeLine.Code].InventoryItemId,
                        Quantity = quantity,
                        CreatedAt = order.CreatedAt,
                    };

                    switch (order.Status)
                    {
                        case OrderStatus.Confirmed:
                            reservation.Status = ResourceHoldStatus.Committed;
                            reservation.ResolvedAt = paidAt;
                            moves.Add(SaleMove(paidAt, recipeLine.Code, quantity, line, lineCosts));
                            demand[recipeLine.Code] += quantity;
                            break;
                        case OrderStatus.Cancelled:
                            reservation.Status = ResourceHoldStatus.Released;
                            reservation.ResolvedAt = cancelledAt;
                            if (hasCharge)
                            {
                                moves.Add(
                                    SaleMove(paidAt, recipeLine.Code, quantity, line, lineCosts)
                                );
                                moves.Add(
                                    new Move
                                    {
                                        At = cancelledAt,
                                        Code = recipeLine.Code,
                                        Type = StockMovementType.Return,
                                        Change = quantity,
                                        RefType = StockReferenceTypes.OrderLine,
                                        RefId = line.OrderLineId,
                                    }
                                );
                                demand[recipeLine.Code] += quantity;
                            }

                            break;
                        case OrderStatus.Pending:
                            reservation.Status = ResourceHoldStatus.Reserved;
                            reserved[recipeLine.Code] += quantity;
                            break;
                        default:
                            reservation.Status = ResourceHoldStatus.Released;
                            reservation.ResolvedAt = order.ExpiresAt ?? order.CreatedAt;
                            break;
                    }

                    reservations.Add(reservation);
                }
            }
        }

        await SeedEventGiftsAsync(
            db,
            byCode,
            moves,
            reserved,
            demand,
            now,
            shiftLead ?? admin,
            cancellationToken
        );

        var wasteTotals = Items.ToDictionary(s => s.Code, _ => 0m);
        foreach (var waste in Wastes)
        foreach (var (code, quantity) in waste.Lines)
            wasteTotals[code] += quantity;

        var earliestSale = moves.Count > 0 ? moves.Min(m => m.At) : now;
        var openingAt = Min(now.AddDays(-60), earliestSale.AddDays(-1));
        var receipts = new List<StockReceipt>();
        var openingBySupplier = Items.GroupBy(s => s.Supplier);
        foreach (var group in openingBySupplier)
        {
            var lines = group
                .Select(s =>
                    (
                        s.Code,
                        Quantity: s.LowStock
                            ? Math.Ceiling((demand[s.Code] + wasteTotals[s.Code] + 0.4m * s.Threshold) * 10m)
                                / 10m
                            : Math.Ceiling(demand[s.Code] * 1.5m + s.Threshold * 2m),
                        Cost: s.UnitCost
                    )
                )
                .ToList();
            receipts.Add(
                BuildReceipt(
                    openingAt,
                    group.Key,
                    "Nhập kho ban đầu",
                    manager,
                    lines,
                    byCode,
                    moves
                )
            );
        }

        var itemSeeds = Items.ToDictionary(s => s.Code);
        foreach (var restock in Restocks)
        {
            var lines = restock
                .Codes.Select(code =>
                    (
                        Code: code,
                        Quantity: Math.Ceiling(
                            Math.Max(demand[code] * 0.25m, itemSeeds[code].Threshold)
                        ),
                        Cost: OrderPricing.RoundToDong(itemSeeds[code].UnitCost * restock.CostFactor)
                    )
                )
                .ToList();
            receipts.Add(
                BuildReceipt(
                    now.AddDays(-restock.DaysAgo).AddHours(-3),
                    restock.Supplier,
                    restock.Note,
                    manager,
                    lines,
                    byCode,
                    moves
                )
            );
        }

        var wasteSheets = new List<WasteSheet>();
        foreach (var seed in Wastes)
        {
            var at = now.AddDays(-seed.DaysAgo).AddHours(-1);
            var sheet = new WasteSheet
            {
                WasteDate = BusinessTime.LocalDate(at),
                Reason = seed.Reason,
                Note = seed.Note,
                CreatedByUserId = shiftLead,
                CreatedAt = at,
            };
            foreach (var (code, quantity) in seed.Lines)
            {
                var line = new WasteSheetLine
                {
                    InventoryItemId = byCode[code].InventoryItemId,
                    Quantity = quantity,
                };
                sheet.Lines.Add(line);
                moves.Add(
                    new Move
                    {
                        At = at,
                        Code = code,
                        Type = StockMovementType.Waste,
                        Change = -quantity,
                        RefType = StockReferenceTypes.Waste,
                        ResolveRefId = () => sheet.WasteSheetId,
                        Reason = seed.Note,
                        Actor = shiftLead,
                        OnPosted = (change, cost) =>
                        {
                            line.Quantity = -change;
                            line.UnitCost = cost;
                        },
                    }
                );
            }

            wasteSheets.Add(sheet);
        }

        var stocktakeSheets = new List<StocktakeSheet>();
        foreach (var seed in Stocktakes)
        {
            var at = now.AddDays(-seed.DaysAgo).AddHours(-2);
            var sheet = new StocktakeSheet
            {
                StocktakeDate = BusinessTime.LocalDate(at),
                Note = seed.Note,
                CreatedByUserId = manager,
                CreatedAt = at,
            };
            var codes = seed.Codes ?? Items.Select(s => s.Code).ToArray();
            foreach (var code in codes)
            {
                var line = new StocktakeSheetLine { InventoryItemId = byCode[code].InventoryItemId };
                sheet.Lines.Add(line);
                moves.Add(
                    new Move
                    {
                        At = at,
                        Code = code,
                        Type = StockMovementType.StocktakeAdjustment,
                        RefType = StockReferenceTypes.Stocktake,
                        ResolveRefId = () => sheet.StocktakeSheetId,
                        Reason = seed.Note,
                        Actor = manager,
                        Count = line,
                        CountDelta = seed.Deltas.GetValueOrDefault(code),
                    }
                );
            }

            stocktakeSheets.Add(sheet);
        }

        var balance = Items.ToDictionary(s => s.Code, _ => 0m);
        var cost = Items.ToDictionary(s => s.Code, s => s.UnitCost);
        var lastMoveAt = Items.ToDictionary(s => s.Code, _ => (DateTime?)null);
        var ledger = new List<(StockLedger Entry, Move Move)>();
        var ordered = moves
            .Select((move, index) => (move, index))
            .OrderBy(x => x.move.At)
            .ThenBy(x => x.index)
            .Select(x => x.move);

        foreach (var move in ordered)
        {
            var code = move.Code;
            if (move.Count is { } count)
            {
                var book = balance[code];
                var counted = Math.Max(0m, book + move.CountDelta);
                count.BookQuantity = book;
                count.CountedQuantity = counted;
                count.Difference = counted - book;
                move.Change = counted - book;
            }

            if (move.ReceiptCost is { } receiptCost)
                cost[code] = receiptCost;

            if (move.Type != StockMovementType.Receipt && balance[code] + move.Change < 0m)
            {
                context.Logger.LogWarning(
                    "Inventory seed clamped {Type} for {Code}.",
                    move.Type,
                    code
                );
                move.Change = -balance[code];
            }

            if (move.Change == 0m)
                continue;

            balance[code] += move.Change;
            lastMoveAt[code] = move.At;
            move.OnPosted?.Invoke(move.Change, cost[code]);
            ledger.Add(
                (
                    new StockLedger
                    {
                        InventoryItemId = byCode[code].InventoryItemId,
                        MovementType = move.Type,
                        QuantityChange = move.Change,
                        BalanceAfter = balance[code],
                        UnitCost = cost[code],
                        ReferenceType = move.RefType,
                        ReferenceId = move.RefId,
                        Reason = move.Reason,
                        ActorUserId = move.Actor,
                        OccurredAt = move.At,
                    },
                    move
                )
            );
        }

        foreach (var (lineId, total) in lineCosts)
        {
            var line = orderLines[lineId];
            line.UnitCost = OrderPricing.RoundToDong(total / line.Quantity);
        }

        db.StockReceipts.AddRange(receipts);
        db.WasteSheets.AddRange(wasteSheets);
        db.StocktakeSheets.AddRange(stocktakeSheets);
        db.InventoryReservations.AddRange(reservations);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var (entry, move) in ledger)
        {
            if (move.ResolveRefId is { } resolve)
                entry.ReferenceId = resolve();

            db.StockLedgers.Add(entry);
        }

        foreach (var seed in Items)
        {
            var item = byCode[seed.Code];
            item.QuantityOnHand = balance[seed.Code];
            item.ReservedQuantity = Math.Min(reserved[seed.Code], balance[seed.Code]);
            item.UnitCost = cost[seed.Code];
            item.UpdatedAt = lastMoveAt[seed.Code];
            item.LowStockAlertedAt =
                balance[seed.Code] <= seed.Threshold ? now.AddHours(-2) : null;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        context.Logger.LogInformation(
            "Seeded inventory: {Items} items, {Receipts} receipts, {Ledger} ledger entries, {Reservations} reservations.",
            byCode.Count,
            receipts.Count,
            ledger.Count,
            reservations.Count
        );
    }

    private static Move SaleMove(
        DateTime at,
        string code,
        decimal quantity,
        OrderLine line,
        Dictionary<int, decimal> lineCosts
    ) =>
        new()
        {
            At = at,
            Code = code,
            Type = StockMovementType.Sale,
            Change = -quantity,
            RefType = StockReferenceTypes.OrderLine,
            RefId = line.OrderLineId,
            OnPosted = (change, cost) =>
                lineCosts[line.OrderLineId] =
                    lineCosts.GetValueOrDefault(line.OrderLineId) + -change * cost,
        };

    private static StockReceipt BuildReceipt(
        DateTime at,
        string supplier,
        string note,
        int? actor,
        IReadOnlyList<(string Code, decimal Quantity, decimal Cost)> lines,
        IReadOnlyDictionary<string, InventoryItem> byCode,
        List<Move> moves
    )
    {
        var receipt = new StockReceipt
        {
            SupplierName = supplier,
            ReceivedDate = BusinessTime.LocalDate(at),
            Note = note,
            CreatedByUserId = actor,
            CreatedAt = at,
        };
        foreach (var (code, quantity, cost) in lines)
        {
            receipt.Lines.Add(
                new StockReceiptLine
                {
                    InventoryItemId = byCode[code].InventoryItemId,
                    Quantity = quantity,
                    UnitCost = cost,
                }
            );
            moves.Add(
                new Move
                {
                    At = at,
                    Code = code,
                    Type = StockMovementType.Receipt,
                    Change = quantity,
                    ReceiptCost = cost,
                    RefType = StockReferenceTypes.StockReceipt,
                    ResolveRefId = () => receipt.StockReceiptId,
                    Reason = note,
                    Actor = actor,
                }
            );
        }

        return receipt;
    }

    private static DateTime Min(DateTime a, DateTime b) => a <= b ? a : b;

    private static DateTime Max(DateTime a, DateTime b) => a >= b ? a : b;
}
