namespace Cinema.Application.Interfaces.Orders;

public interface ISeatExpirationService
{
    Task<int> ReleaseStaleHeldSeatsAsync(
        List<int>? showtimeIds,
        CancellationToken cancellationToken
    );

    Task ExpireDueOrdersAsync(CancellationToken cancellationToken);
}
