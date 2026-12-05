using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated, int TotalResults);

/// <summary>Mindbody refused the integration's own credentials / staff token (not the caller's fault).</summary>
public sealed class StudioMindbodyAuthException : StudioException
{
    public StudioMindbodyAuthException(Exception inner)
        : base(HttpStatusCode.BadGateway, "The studio rejected the integration's credentials.", inner) { }
}

/// <summary>
/// The one place that talks to Mindbody: carries the site id and staff token, bounds every call, and turns every Mindbody
/// or transport failure into a <see cref="StudioException"/> with a status and a reason.
/// </summary>
public sealed class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    // Writes are owned by the app: Mindbody carries no idempotency key, so the SDK must never resend one.
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // The SDK's request records default Authorization to "", which HttpClient refuses as a header value; calls made
    // without a staff token drop that header instead.
    private static readonly IReadOnlyList<MindbodyPublicApi.Core.Models.HeaderParam> NoAuthHeader =
        new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) };
    public static readonly RequestOptions Anon = new() { Headers = NoAuthHeader };
    public static readonly RequestOptions AnonNoRetry = new() { MaxRetries = 0, Headers = NoAuthHeader };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public StudioGateway(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        TimeProvider time, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId;
    public TimeProvider Time => _time;

    // ---- calling -------------------------------------------------------------------------------------------------

    /// <summary>Run a call under one total budget linked to the caller's cancellation.</summary>
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw Wrap(ex, write);
        }
        catch (Exception ex) when (ex is SdkException || ex is InvalidOperationException)
        {
            throw Wrap(ex, write);
        }
    }

    /// <summary>Run a call that needs the staff token; a refused token is replaced once.</summary>
    public async Task<T> RunStaffAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                return await RunAsync(async c =>
                {
                    token = await _tokens.GetTokenAsync(c);
                    return await call(token, c);
                }, ct, write);
            }
            catch (StudioMindbodyAuthException) when (attempt == 0 && token is not null)
            {
                await _tokens.InvalidateAsync(token, ct);
            }
        }
    }

    private Exception Wrap(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Mindbody answered with an unreadable body ({Status})", (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300)
                    return write ? new StudioOutcomeUnknownException(rde)
                                 : new StudioException(HttpStatusCode.BadGateway, "The studio sent an answer we could not read.", rde);
                return Translate((int)rde.StatusCode, null, rde);
            case ApiException<RawError> api:
                return Translate((int)api.StatusCode, SafeBody(api.Error), api);
            case ApiException api:
                return Translate((int)api.StatusCode, null, api);
            case SdkTimeoutException to:
                _logger.LogWarning(to, "Mindbody call timed out");
                return write ? new StudioOutcomeUnknownException(to)
                             : new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", to);
            case SdkConnectionException cx:
                _logger.LogWarning(cx, "Mindbody call could not complete");
                return write ? new StudioOutcomeUnknownException(cx)
                             : new StudioException(HttpStatusCode.BadGateway, "The studio could not be reached.", cx);
            case AuthSchemeException au:
                _logger.LogError(au, "Mindbody credentials missing");
                return new StudioException(HttpStatusCode.BadGateway, "The studio integration is not configured.", au);
            case OperationCanceledException oce:
                _logger.LogWarning(oce, "Mindbody call exceeded its budget");
                return write ? new StudioOutcomeUnknownException(oce)
                             : new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", oce);
            default:
                _logger.LogError(ex, "Unexpected Mindbody integration failure");
                return new StudioException(HttpStatusCode.BadGateway, "The studio could not process the request.", ex);
        }
    }

    private Exception Translate(int status, string? body, Exception inner)
    {
        var reason = ExtractReason(body);
        _logger.LogWarning("Mindbody refused a call with {Status}: {Reason}", status, reason ?? "(no reason)");
        if (status is 401 or 403)
            return new StudioMindbodyAuthException(inner);
        if (status == 429)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is busy; please try again shortly.", inner);
        if (status is >= 400 and < 500)
            return new StudioException(status, reason ?? "The studio refused the request.", inner);
        return new StudioException(HttpStatusCode.BadGateway, "The studio is unavailable.", inner);
    }

    private static string? SafeBody(RawError e)
    {
        try { return e.ReadAsString(); } catch { return null; }
    }

    private static string? ExtractReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "Error", "error" })
                    if (doc.RootElement.TryGetProperty(name, out var err) && err.ValueKind == JsonValueKind.Object
                        && err.TryGetProperty("Message", out var msg) && msg.ValueKind == JsonValueKind.String)
                        return msg.GetString();
                if (doc.RootElement.TryGetProperty("Message", out var m2) && m2.ValueKind == JsonValueKind.String)
                    return m2.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    // ---- paging --------------------------------------------------------------------------------------------------

    /// <summary>Walk Limit/Offset pages up to a page cap; <see cref="PagedResult{T}.Truncated"/> says the cap stopped the walk.</summary>
    public async Task<PagedResult<T>> ReadPagesAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page,
        CancellationToken ct, int maxPages = MaxPages)
    {
        var all = new List<T>();
        int total = 0;
        for (var i = 0; i < maxPages; i++)
        {
            var offset = i * PageSize;
            var (items, t) = await RunAsync(c => page(offset, PageSize, c), ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = Math.Max(t ?? 0, all.Count);
            if (count == 0 || all.Count >= total || (t is null && count < PageSize)) return new(all, false, total);
        }
        return new(all, all.Count < total, total);
    }

    // ---- the site's clock ----------------------------------------------------------------------------------------

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _zoneLoaded < TimeSpan.FromHours(12)) return _zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _zoneLoaded < TimeSpan.FromHours(12)) return _zone;
            var sites = await RunAsync(c => _client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = int.TryParse(_settings.SiteId, out var sid) ? new[] { sid } : null,
            }, Anon, c), ct);
            var name = sites.Sites?.FirstOrDefault()?.TimeZone;
            TimeZoneInfo? zone = null;
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { zone = TimeZoneInfo.FindSystemTimeZoneById(name); }
                catch (TimeZoneNotFoundException) { }
                catch (InvalidTimeZoneException) { }
            }
            if (zone is null)
            {
                _logger.LogError("The studio time zone '{Zone}' is not known on this machine", name);
                throw new StudioException(HttpStatusCode.BadGateway, "The studio time zone could not be determined.");
            }
            _zone = zone;
            _zoneLoaded = _time.GetUtcNow();
            return zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    /// <summary>
    /// Mindbody gives site-local clock times without an offset, and the SDK stamps such a time with THIS MACHINE's local
    /// offset (not UTC). So a time carrying the machine's offset is a site-local clock reading; a time carrying any other
    /// offset is a real instant. The result always carries the site's real offset for that date.
    /// </summary>
    public static DateTimeOffset ToSiteTime(DateTimeOffset value, TimeZoneInfo zone)
    {
        var clock = DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified);
        if (value.Offset == TimeZoneInfo.Local.GetUtcOffset(clock))
        {
            if (zone.IsInvalidTime(clock)) clock = clock.AddHours(1);
            return new DateTimeOffset(clock, zone.GetUtcOffset(clock));
        }
        return TimeZoneInfo.ConvertTime(value, zone);
    }

    /// <summary>A date as Mindbody compares it: a time on that date that stays there after the SDK converts to UTC.</summary>
    public static DateTimeOffset DateWire(DateOnly date, bool endOfDay = false) =>
        new(date.ToDateTime(endOfDay ? new TimeOnly(23, 59, 59) : TimeOnly.MinValue), TimeSpan.Zero);

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }
}
