namespace Cinema.Application.Options;

public class GatewayHttpOptions
{
    public const string SectionName = "GatewayHttp";

    public int TimeoutSeconds { get; set; } = 30;
}
