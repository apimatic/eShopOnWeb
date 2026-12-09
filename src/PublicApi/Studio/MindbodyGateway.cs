using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody calls go through: staff token, site id, per-call write retries off,
/// and a single mapping from SDK failures to <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>A read: the SDK may retry it; a refused staff token is refreshed once.</summary>
    public async Task<T> ReadAsync<T>(string op, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && (int)ex.StatusCode == 401)
            {
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is SdkException or JsonException)
            {
                throw Translate(op, ex, write: false);
            }
        }
    }

    /// <summary>A write: never resent by the SDK. A failure that may have been applied is an unknown outcome.</summary>
    public async Task<T> WriteAsync<T>(string op, Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token, NoRetry, ct);
        }
        catch (Exception ex) when (ex is SdkException or JsonException)
        {
            throw Translate(op, ex, write: true);
        }
    }

    private StudioException Translate(string op, Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var status = (int)api.StatusCode;
                var (code, message) = ReadError(api.Error);
                _logger.LogWarning("Mindbody {Operation} answered HTTP {Status} code {Code}", op, status, code);
                if (status >= 500)
                    return write
                        ? new StudioUnknownOutcomeException($"The studio could not confirm the request ({op}).", ex)
                        : new StudioException(502, "The studio service failed to answer.", code, ex);
                return status switch
                {
                    400 or 409 or 422 => new StudioException(422, message ?? "The studio refused the request.", code, ex),
                    404 => new StudioException(404, message ?? "Not found in the studio.", code, ex),
                    401 or 403 => new StudioException(502, "The studio service is unavailable (not authorised).", code, ex),
                    429 => new StudioException(503, "The studio service is busy, try again.", code, ex),
                    _ => new StudioException(502, "The studio service refused the request.", code, ex),
                };
            }
            case ResponseDeserializationException rd:
                _logger.LogError("Mindbody {Operation} returned an unreadable body (HTTP {Status})", op, (int)rd.StatusCode);
                if ((int)rd.StatusCode < 300 && write)
                    return new StudioUnknownOutcomeException($"The studio reply could not be read ({op}).", ex);
                return new StudioException(502, "The studio returned a reply that could not be processed.", null, ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Operation} timed out", op);
                return write ? new StudioUnknownOutcomeException($"The studio did not answer in time ({op}).", ex)
                             : new StudioException(504, "The studio did not answer in time.", null, ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody {Operation} connection failure", op);
                return write ? new StudioUnknownOutcomeException($"The studio could not be reached ({op}).", ex)
                             : new StudioException(502, "The studio could not be reached.", null, ex);
            case AuthSchemeException:
                _logger.LogError("Mindbody credentials missing or unusable for {Operation}", op);
                return new StudioException(503, "The studio service is unavailable.", null, ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed", op);
                return new StudioException(502, "The studio service failed.", null, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                string? msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}
