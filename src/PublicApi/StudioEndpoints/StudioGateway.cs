using System;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place Mindbody is called from: adds the site id and staff token to every request, re-issues a
/// rejected token once, translates SDK failures into <see cref="StudioException"/>, and holds the small
/// expiring caches of studio reference data (so a process that runs for weeks still sees studio changes).
/// </summary>
public class StudioGateway
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<StudioOptions> _options;
    private readonly ILogger<StudioGateway> _logger;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, object Value)> _cache = new();

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<StudioOptions> options, ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _options.CurrentValue.SiteId!;

    /// <summary>
    /// Runs one Mindbody call with the staff token. A 401 (and, for reads, a 403) re-issues the token once.
    /// API failures are translated; connection/timeout failures are NOT, because a write must settle its own
    /// unknown outcome (see <see cref="ReadAsync{T}"/> for reads).
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool retryOnForbidden = true)
    {
        var token = await TokenAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized
                                      || (retryOnForbidden && ex.StatusCode == HttpStatusCode.Forbidden))
        {
            _logger.LogWarning("Mindbody rejected the staff token ({Status}); issuing a new one", (int)ex.StatusCode);
            await _tokens.InvalidateAsync(token, ct);
            var fresh = await TokenAsync(ct);
            try { return await call(fresh); }
            catch (ApiException ex2) { throw TranslateApi(ex2); }
        }
        catch (ApiException ex)
        {
            throw TranslateApi(ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new StudioException(502, "The studio rejected the application's credentials.", "studio_auth", ex);
        }
    }

    /// <summary>Runs a read; every SDK failure becomes a <see cref="StudioException"/>.</summary>
    public async Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        try { return await CallAsync(call, ct); }
        catch (SdkConnectionException ex) { throw TransportFailure(ex); }
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        try { return await _tokens.GetAsync(ct); }
        catch (ApiException ex)
        {
            _logger.LogError("Mindbody IssueToken failed with {Status}", (int)ex.StatusCode);
            throw new StudioException(502, "The studio rejected the application's credentials.", "studio_auth", ex);
        }
        catch (SdkConnectionException ex) { throw TransportFailure(ex); }
        catch (AuthSchemeException ex)
        {
            throw new StudioException(502, "The studio rejected the application's credentials.", "studio_auth", ex);
        }
    }

    public StudioException TranslateApi(ApiException ex)
    {
        var (message, code) = ReadBody(ex);
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Mindbody answered {Status} {Method} {Path}: {Code} {Message}",
            status, ex.Method, ex.RequestUri?.AbsolutePath, code, message);

        if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            return new StudioException(502, "The studio returned a response that could not be processed.", "studio_bad_response", ex);
        return TranslateStatus(status, message, code, ex);
    }

    private static StudioException TranslateStatus(int status, string? message, string? code, Exception ex) => status switch
    {
        401 or 403 => new StudioException(502, "The studio rejected the application's request.", "studio_auth", ex),
        429 => new StudioException(503, "The studio is busy, try again shortly.", "studio_busy", ex),
        404 => new StudioException(404, message ?? "Not found.", code, ex),
        409 => new StudioException(409, message ?? "Conflict.", code, ex),
        >= 400 and < 500 => new StudioException(422, message ?? "The studio refused the request.", code, ex),
        _ => new StudioException(502, "The studio is unavailable.", "studio_unavailable", ex),
    };

    private static (string? Message, string? Code) ReadBody(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var m = e.TryGetProperty("Message", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
                    var c = e.TryGetProperty("Code", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() : null;
                    return (m, c);
                }
            }
            catch (JsonException) { }
        }
        return (null, null);
    }

    public static string? MessageOf(ApiException ex) => ReadBody(ex).Message;

    public static StudioException TransportFailure(Exception ex) => ex is SdkTimeoutException
        ? new StudioException(504, "The studio did not answer in time.", "studio_timeout", ex)
        : new StudioException(502, "The studio could not be reached.", "studio_unreachable", ex);

    /// <summary>Caches studio reference data for a while; never used for claims or bookings.</summary>
    public async Task<T> CachedAsync<T>(string key, TimeSpan ttl, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out var hit) && hit.Expires > DateTimeOffset.UtcNow) return (T)hit.Value;
        var value = await load();
        _cache[key] = (DateTimeOffset.UtcNow + ttl, value);
        return value;
    }
}
