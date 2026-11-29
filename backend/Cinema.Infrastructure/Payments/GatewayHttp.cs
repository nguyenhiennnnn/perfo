using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cinema.Application.Options;
using Cinema.Shared.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cinema.Infrastructure.Payments;

internal static class GatewayHttp
{
    public const int SnippetMaxLength = 300;

    private const string UserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) "
        + "Chrome/124.0.0.0 Safari/537.36 PerfoCinema/1.0";

    public static void Configure(HttpClient client, GatewayHttpOptions options)
    {
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public static HttpMessageHandler CreateHandler() =>
        new SocketsHttpHandler { AllowAutoRedirect = false };

    public static IHttpClientBuilder AddGatewayHttpClient<TClient>(this IServiceCollection services)
        where TClient : class =>
        services
            .AddHttpClient<TClient>(
                (sp, client) =>
                    Configure(client, sp.GetRequiredService<IOptions<GatewayHttpOptions>>().Value)
            )
            .ConfigurePrimaryHttpMessageHandler(CreateHandler);

    public static async Task<T> PostJsonAsync<T>(
        HttpClient client,
        string url,
        object payload,
        JsonSerializerOptions jsonOptions,
        ILogger logger,
        string gatewayName,
        CancellationToken cancellationToken
    )
        where T : class
    {
        using var response = await client.PostAsJsonAsync(url, payload, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var status = (int)response.StatusCode;

        if (!LooksLikeJson(body))
        {
            var location = response.Headers.Location?.ToString();
            logger.LogError(
                "{Gateway}NonJsonResponse Url {Url} Status {Status} ContentType {ContentType} Location {Location} Body {Body}",
                gatewayName,
                url,
                status,
                response.Content.Headers.ContentType?.MediaType,
                location,
                Truncate(body)
            );
            var message = response.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest
                ? string.Format(Messages.Gateway_RedirectedResponse, gatewayName, status, location ?? "?")
                : string.Format(Messages.Gateway_NonJsonResponse, gatewayName, status);
            throw new GatewayHttpException(message);
        }

        try
        {
            var result = JsonSerializer.Deserialize<T>(body, jsonOptions);
            if (result is null)
                throw new GatewayHttpException(
                    string.Format(Messages.Gateway_EmptyResponse, gatewayName, status)
                );
            return result;
        }
        catch (JsonException ex)
        {
            logger.LogError(
                ex,
                "{Gateway}InvalidJson Url {Url} Status {Status} Body {Body}",
                gatewayName,
                url,
                status,
                Truncate(body)
            );
            throw new GatewayHttpException(
                string.Format(Messages.Gateway_InvalidJsonResponse, gatewayName, status)
            );
        }
    }

    private static bool LooksLikeJson(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        return trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '[');
    }

    private static string Truncate(string body)
    {
        var singleLine = body.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= SnippetMaxLength
            ? singleLine
            : singleLine[..SnippetMaxLength] + "…";
    }
}

internal sealed class GatewayHttpException(string message) : Exception(message);
