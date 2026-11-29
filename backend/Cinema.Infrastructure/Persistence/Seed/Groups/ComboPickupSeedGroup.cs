using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence.Seed.Orders;
using Microsoft.Extensions.Logging;

namespace Cinema.Infrastructure.Persistence.Seed.Groups;

internal sealed class ComboPickupSeedGroup : ISeedGroup
{
    public string Name => "combo-pickup";

    public async Task SeedAsync(SeedContext context, CancellationToken cancellationToken)
    {
        var c = await OrderSeedContext.CreateAsync(context, cancellationToken);
        if (c is null)
            return;

        const string code = OrderSeedCodes.ComboPartialPickup;
        if (await c.ExistsAsync(code))
            return;

        if (
            !c.Staff.TryGetValue(SeedEmails.Employee, out var cashier)
            || !c.Combos.TryGetValue(OrderSeedCombos.Solo, out var solo)
        )
        {
            c.Logger.LogWarning("Skip seeding order {OrderCode}: missing staff or combo.", code);
            return;
        }

        var picker = c.Staff.GetValueOrDefault(SeedEmails.ShiftLead) ?? cashier;
        var order = OrderSeedKit.NewOrder(
            code,
            OrderType.Combo,
            SalesChannel.Counter,
            c.Now.AddHours(-3),
            c.Settings.HoldDurationMinutes,
            null,
            "Đặng Quốc Bảo",
            "0912345678",
            cashier.EmployeeId
        );
        var line = OrderSeedKit.AddCombo(order, solo, 3, null);
        OrderSeedKit.FinalizeAmounts(order);

        var paidAt = order.CreatedAt.AddMinutes(1);
        OrderSeedKit.AddCashCharge(
            order,
            order.FinalAmount,
            OrderSeedKit.RoundUpTo(order.FinalAmount, 50_000m),
            paidAt,
            cashier.UserId
        );
        OrderSeedKit.AddComboHolds(order, ResourceHoldStatus.Committed, paidAt);
        order.Status = OrderStatus.Confirmed;

        var batches = new (int Quantity, SeedStaff Staff, TimeSpan After)[]
        {
            (1, cashier, TimeSpan.FromMinutes(15)),
            (1, picker, TimeSpan.FromMinutes(70)),
        };
        foreach (var (quantity, staff, after) in batches)
        {
            line.QuantityFulfilled += quantity;
            c.Db.ComboPickups.Add(
                new ComboPickup
                {
                    Order = order,
                    OrderLine = line,
                    Quantity = quantity,
                    PickedUpByUserId = staff.UserId,
                    PickedUpAt = order.CreatedAt + after,
                }
            );
        }

        await c.SaveAsync(order, null, []);
    }
}
