using Cinema.Application.DTOs.Orders;

namespace Cinema.Application.Interfaces.Orders;

public interface ITicketCheckInService
{
    Task<CheckinResponse> CheckInAsync(
        CheckinRequest request,
        CancellationToken cancellationToken
    );
}
