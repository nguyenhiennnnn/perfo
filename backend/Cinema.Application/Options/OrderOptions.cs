namespace Cinema.Application.Options;

public class OrderOptions
{
    public const string SectionName = "Booking";

    public int CustomerLookupLimit { get; set; } = 20;
    public int BulkDeleteLimit { get; set; } = 50;

    public int BookingCodeMaxAttempts { get; set; } = 5;

    public int DefaultPageSize { get; set; } = 20;

    public int MaxPageSize { get; set; } = 100;
}
