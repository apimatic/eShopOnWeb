using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the studio (Mindbody): adds the staff token and the site, and turns every SDK failure
/// into a <see cref="StudioException"/> with one mapping, so each failure kind is handled the same way everywhere.
/// </summary>
public sealed class StudioGateway
{
    private static readonly TimeSpan ZoneCacheLife = TimeSpan.FromHours(1);

    private readonly StudioTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;

    public StudioGateway(MindbodyPublicApiClient client, StudioTokenProvider tokens, MindbodySettings settings, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>Every SDK request record defaults the site to the sandbox: always set it from settings.</summary>
    public string SiteId { get; }

    /// <summary>Runs a studio call with the staff token. A refused (expired) token is replaced once and the call sent again.</summary>
    public async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            // Remedy for "the staff token expired": drop it, issue a new one, send the call once more.
            _tokens.Invalidate(token);
            var fresh = await _tokens.GetAsync(ct);
            try
            {
                return await call(fresh);
            }
            catch (Exception second) when (second is not StudioException)
            {
                throw Translate(second, ct);
            }
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, ct);
        }
    }

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _zoneFetched < ZoneCacheLife)
        {
            return _zone;
        }

        var response = await CallAsync(auth => Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = auth,
            RequestSiteIds = [int.Parse(SiteId)],
        },
        // This operation's request record has no SiteId member, so the site goes in as a header.
        new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId)] },
        ct), ct);

        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new StudioException(502, "The studio did not report its time zone.");
        }

        try
        {
            _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Studio time zone {ZoneId} is not known on this host.", id);
            throw new StudioException(502, "The studio's time zone is not recognised.");
        }

        _zoneFetched = DateTimeOffset.UtcNow;
        return _zone;
    }

    private Exception Translate(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case OperationCanceledException when ct.IsCancellationRequested:
                return new StudioUnknownOutcomeException(504, "The studio did not answer in time.", ex);
            case SdkTimeoutException:
                return new StudioUnknownOutcomeException(504, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioUnknownOutcomeException(502, "The studio could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or could not be applied.");
                return new StudioException(502, "The studio is unavailable.", null, ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Studio answered {Status} with a body that could not be read.", (int)rde.StatusCode);
                // A 2xx we cannot read: the call may have worked. Anything else: the studio refused; only the detail is lost.
                return (int)rde.StatusCode is >= 200 and < 300
                    ? new StudioUnknownOutcomeException(502, "The studio's answer could not be processed.", ex)
                    : MapRefusal((int)rde.StatusCode, null, null, ex);
            case ApiException<RawError> api:
                var (code, message) = ReadError(api.Error);
                return MapRefusal((int)api.StatusCode, code, message, ex);
            case ApiException api:
                return MapRefusal((int)api.StatusCode, null, null, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio.");
                return new StudioException(502, "The studio is unavailable.", null, ex);
        }
    }

    private Exception MapRefusal(int status, string? code, string? message, Exception inner)
    {
        // The studio did not accept OUR credentials or quota: the caller did nothing wrong.
        if (status is 401 or 403)
        {
            _logger.LogError("Studio refused our credentials (HTTP {Status}, {Code}).", status, code);
            return new StudioException(502, "The studio is unavailable.", code, inner);
        }

        if (status == 429)
        {
            return new StudioException(503, "The studio is busy; try again shortly.", code, inner);
        }

        // 5xx (or anything unmapped): the write may have been carried out.
        if (status is < 400 or >= 500)
        {
            _logger.LogError("Studio answered HTTP {Status} ({Code}).", status, code);
            return new StudioUnknownOutcomeException(502, "The studio could not carry out the request.", inner);
        }

        _logger.LogWarning("Studio refused the request: HTTP {Status}, code {Code}.", status, code);
        return new StudioException(status, string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message, code, inner);
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? Str(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (Str("Code"), Str("Message"));
            }
        }
        catch (JsonException)
        {
        }

        return (null, null);
    }
}
