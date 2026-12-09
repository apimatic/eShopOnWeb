using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that calls Mindbody: attaches the site id and staff token, refreshes the token once on a
/// refusal, and turns every SDK failure into a <see cref="StudioException"/> (or, for a write whose
/// connection failed, an <see cref="UnknownOutcomeException"/> to be settled by the caller).
/// </summary>
public sealed class StudioGateway
{
    private readonly StudioTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;
    private readonly string _siteId;
    private readonly object _zoneLock = new();
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _siteId;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens, IOptions<MindbodyOptions> options, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        _siteId = options.Value.SiteId!;
    }

    /// <summary>Runs a read. <paramref name="call"/> receives the site id and the staff token.</summary>
    public Task<T> ReadAsync<T>(Func<string, string, CancellationToken, Task<T>> call, CancellationToken ct) => RunAsync(call, false, ct);

    /// <summary>Runs a write; a transport failure surfaces as <see cref="UnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(Func<string, string, CancellationToken, Task<T>> call, CancellationToken ct) => RunAsync(call, true, ct);

    private async Task<T> RunAsync<T>(Func<string, string, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(_siteId, token, ct);
            }
            catch (ApiException ex) when (attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                _logger.LogWarning("Studio call refused with {Status}; refreshing the staff token once", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case OperationCanceledException when write:
            case SdkConnectionException when write:
                _logger.LogWarning("Studio write has an unknown outcome: {Type}", ex.GetType().Name);
                return new UnknownOutcomeException(ex);
            case OperationCanceledException:
                return ex;
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio system unreachable");
                return new StudioException(503, "studio_unavailable", "The studio system did not answer in time. Please try again.", ex);
            case ResponseDeserializationException rde:
                if ((int)rde.StatusCode is >= 200 and < 300 && write)
                    return new UnknownOutcomeException(ex);
                _logger.LogWarning("Studio returned an unreadable body, status {Status}", (int)rde.StatusCode);
                return Refusal((int)rde.StatusCode, null);
            case ApiException api:
                return Refusal((int)api.StatusCode, (api as ApiException<RawError>)?.Error);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are not usable");
                return new StudioException(503, "studio_unavailable", "The studio system is not available right now.", ex);
            default:
                return ex;
        }
    }

    private StudioException Refusal(int status, RawError? raw)
    {
        string? message = null, code = null;
        if (raw != null)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.ReadAsString());
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                    if (err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                }
            }
            catch (Exception) { /* not JSON: use the generic reason */ }
        }

        _logger.LogWarning("Studio refused the request: status {Status}, code {Code}", status, code);
        if (status is 401 or 403 or 429 or >= 500)
            return new StudioException(503, "studio_unavailable", "The studio system is not available right now. Please try again.");
        return new StudioException(status == 404 ? 404 : 422, code ?? "studio_refused", message ?? "The studio could not carry out the request.");
    }

    /// <summary>The studio's time zone (cached; refreshed every six hours).</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        lock (_zoneLock)
        {
            if (_zone != null && DateTimeOffset.UtcNow - _zoneFetched < TimeSpan.FromHours(6)) return _zone;
        }

        // GetSites declares no SiteId member on its request record, but Mindbody needs the header: add it per call.
        var sites = await ReadAsync((site, token, c) => Client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token },
            new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", site)] },
            c), ct);
        var mine = sites.Sites?.FirstOrDefault(x => x.Id?.ToString(System.Globalization.CultureInfo.InvariantCulture) == _siteId) ?? sites.Sites?.FirstOrDefault();
        var id = mine?.TimeZone;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id ?? throw new TimeZoneNotFoundException());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Studio time zone {Zone} is unknown on this host", id);
            throw new StudioException(503, "studio_unavailable", "The studio's time zone could not be determined.", ex);
        }

        lock (_zoneLock)
        {
            _zone = zone;
            _zoneFetched = DateTimeOffset.UtcNow;
        }
        return zone;
    }
}
