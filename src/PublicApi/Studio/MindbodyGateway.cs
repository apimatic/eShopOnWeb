using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls Mindbody: adds the staff token, re-issues it once when refused, and turns every SDK failure
/// into a <see cref="StudioException"/> (or <see cref="AmbiguousWriteException"/> for a write whose outcome is unknown).
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>Some operations have no SiteId member on their request record; this sends the header for them.</summary>
    public RequestOptions SiteHeader { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
        SiteHeader = new RequestOptions { Headers = [new HeaderParam("SiteId", SiteId)] };
    }

    public Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => RunAsync(call, write: false, ct);

    public Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => RunAsync(call, write: true, ct);

    private async Task<T> RunAsync<T>(Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                // A refused call did nothing: take a fresh token and send once more.
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
                token = await _tokens.GetAsync(ct, rejectedToken: token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var (code, message) = ReadProviderError(api);
                _logger.LogWarning("Mindbody answered {Status} {Code} for {Method} {Path}", status, code, api.Method, api.RequestUri?.AbsolutePath);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                    return write ? new AmbiguousWriteException(ex) : StudioException.Unavailable("The studio system returned an unreadable answer.", ex);
                return status switch
                {
                    >= 500 when write => new AmbiguousWriteException(ex), // the provider may have acted before failing
                    404 => StudioException.NotFound(Reason(message)),
                    409 => StudioException.Conflict(Reason(message)),
                    401 or 403 or 429 or >= 500 => StudioException.Unavailable("The studio system is temporarily unavailable.", ex),
                    >= 400 => StudioException.Unprocessable(Reason(message)),
                    _ => StudioException.Unavailable("The studio system is temporarily unavailable.", ex),
                };
            case SdkConnectionException:
                _logger.LogWarning("Mindbody connection failure ({Type})", ex.GetType().Name);
                return write ? new AmbiguousWriteException(ex) : StudioException.Unavailable("The studio system did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError("Mindbody credentials are not usable");
                return StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
    }

    private static string Reason(string? message) =>
        string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : $"The studio system refused the request: {message}";

    private static (string? Code, string? Message) ReadProviderError(ApiException api)
    {
        if (api is not ApiException<RawError> raw)
            return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}
