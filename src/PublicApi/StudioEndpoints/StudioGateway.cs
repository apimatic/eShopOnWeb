using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place the app talks to Mindbody. Owns the staff user token (re-issued before it expires, so the
/// process can run for weeks), the paged walks, the cached studio reference data, the total time budget and the
/// translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public sealed class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public StudioGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, IMemoryCache cache,
        TimeProvider time, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.SiteId!;
    public DateTimeOffset UtcNow => _time.GetUtcNow();

    // ---------------------------------------------------------------- budget, token, failure translation

    /// <summary>Runs <paramref name="work"/> under the request's total budget.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio did not answer in time.");
        }
    }

    private async Task<string> GetTokenAsync(bool forceNew, string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var stale = forceNew ? _token == rejected : _token is null || _tokenExpires - _time.GetUtcNow() <= TokenRefreshMargin;
            if (!stale && _token is not null)
                return _token;

            IssueResponse response;
            try
            {
                response = await _client.UserToken.IssueToken(new()
                {
                    SiteId = _settings.SiteId!,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password }
                }, cancellationToken: ct);
            }
            catch (SdkException ex)
            {
                throw Translate(ex);
            }
            if (string.IsNullOrEmpty(response.AccessToken))
                throw StudioException.Unavailable("The studio did not issue an access token.");
            _token = response.AccessToken;
            // Without an Expires, re-issue within the hour rather than trust a token forever.
            _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
            _logger.LogInformation("Mindbody staff token issued, valid until {Expires:o}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>
    /// Runs one SDK call with the staff token. A 401 means the token is no longer good: it is replaced and the
    /// call is made once more. Raw SDK exceptions propagate (writes settle unknown outcomes themselves).
    /// </summary>
    public async Task<T> Call<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        var token = await GetTokenAsync(false, null, ct);
        try
        {
            return await op(token);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            _logger.LogWarning("Mindbody rejected the staff token; issuing a new one");
            return await op(await GetTokenAsync(true, token, ct));
        }
    }

    /// <summary>A read: any failure becomes a StudioException.</summary>
    public async Task<T> Read<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        try
        {
            return await Call(op, ct);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException api:
                var status = (int)api.StatusCode;
                var (code, message) = ReadProviderError(api);
                _logger.LogWarning("Mindbody answered {Status} code={Code} on {Method} {Path}", status, code, api.Method, api.RequestUri?.AbsolutePath);
                if (status is 401 or 403 or 429 || status >= 500 || status < 400)
                    return StudioException.Unavailable("The studio is temporarily unavailable.", ex);
                if (message is not null && (message.Contains("pay", StringComparison.OrdinalIgnoreCase)
                                            || message.Contains("pricing option", StringComparison.OrdinalIgnoreCase)))
                    return new StudioException(402, message, ex);
                return new StudioException(422, message ?? "The studio refused the request.", ex);
            case SdkTimeoutException:
                return StudioException.Unavailable("The studio did not answer in time.", ex);
            case SdkConnectionException:
                return StudioException.Unavailable("The studio could not be reached.", ex);
            default:
                return StudioException.Unavailable("The studio is temporarily unavailable.", ex);
        }
    }

    private static (string? Code, string? Message) ReadProviderError(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e))
                {
                    var code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                    var msg = e.TryGetProperty("Message", out var m) ? m.GetString() : null;
                    return (code, msg);
                }
            }
        }
        catch (JsonException)
        {
            // not JSON: nothing to carry
        }
        return (null, null);
    }

    // ---------------------------------------------------------------- paging

    /// <summary>Walks every page; an empty page, or the page cap, ends the walk. Truncated says the cap did.</summary>
    public async Task<(List<TItem> Items, bool Truncated)> Walk<TPage, TItem>(
        Func<int, int, Task<TPage>> fetch, Func<TPage, IReadOnlyList<TItem>?> items, Func<TPage, int?> total)
    {
        var all = new List<TItem>();
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await fetch(PageSize, all.Count);
            var batch = items(response) ?? [];
            all.AddRange(batch);
            var totalResults = total(response);
            if (batch.Count == 0 || (totalResults is not null && all.Count >= totalResults))
                return (all, false);
        }
        return (all, true);
    }

    /// <summary>A walk whose result is used to validate input: never answers from a partial set.</summary>
    public async Task<List<T>> WalkComplete<TPage, T>(Func<int, int, Task<TPage>> fetch, Func<TPage, IReadOnlyList<T>?> items, Func<TPage, int?> total, string what)
    {
        var (all, truncated) = await Walk(fetch, items, total);
        if (truncated)
            throw StudioException.Unavailable($"Could not read the studio's {what} in full.");
        return all;
    }

    // ---------------------------------------------------------------- reference data (cached with a TTL)

    private async Task<T> Cached<T>(string key, Func<Task<T>> load)
    {
        if (_cache.TryGetValue($"studio:{key}", out T? hit) && hit is not null)
            return hit;
        var value = await load();
        _cache.Set($"studio:{key}", value, ReferenceTtl);
        return value;
    }

    public Task<TimeZoneInfo> GetSiteTimeZone(CancellationToken ct) => Cached("tz", async () =>
    {
        var response = await Read(token => _client.SiteApi.GetSites(new() { Authorization = token },
            new RequestOptions { Headers = [new HeaderParam("SiteId", SiteId)] }, ct), ct);
        var site = response.Sites?.FirstOrDefault(s => s.Id?.ToString() == SiteId) ?? response.Sites?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(site?.TimeZone))
            throw StudioException.Unavailable("The studio's time zone is not known.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(site.TimeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw StudioException.Unavailable($"The studio's time zone '{site.TimeZone}' is not recognised.", ex);
        }
    });

    public Task<IReadOnlyList<Location>> GetLocations(CancellationToken ct) => Cached<IReadOnlyList<Location>>("locations", async () =>
        await WalkComplete(
            (limit, offset) => Read(t => _client.SiteApi.GetLocations(new() { SiteId = SiteId, Authorization = t, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct), ct),
            r => r.Locations, r => r.PaginationResponse?.TotalResults, "locations"));

    public Task<IReadOnlyList<SessionType>> GetSessionTypes(CancellationToken ct) => Cached<IReadOnlyList<SessionType>>("sessiontypes", async () =>
        await WalkComplete(
            (limit, offset) => Read(t => _client.SiteApi.GetSessionTypes(new() { SiteId = SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct), ct),
            r => r.SessionTypes, r => r.PaginationResponse?.TotalResults, "session types"));

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) => Cached<IReadOnlyList<string>>("referrals", async () =>
        (await Read(t => _client.ClientApi.GetClientReferralTypes(new() { SiteId = SiteId, Authorization = t }, cancellationToken: ct), ct)).ReferralTypes ?? []);

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) => Cached<IReadOnlyList<string>>("requiredfields", async () =>
        (await Read(t => _client.ClientApi.GetRequiredClientFields(new() { SiteId = SiteId, Authorization = t }, cancellationToken: ct), ct)).RequiredClientFields ?? []);

    /// <summary>The session type, when the studio offers it online as an appointment; otherwise null.</summary>
    public async Task<SessionType?> FindAppointmentSessionType(int sessionTypeId, CancellationToken ct) =>
        (await GetSessionTypes(ct)).FirstOrDefault(s => s.Id == sessionTypeId && s.Type == Type1.Appointment);

    // ---------------------------------------------------------------- time

    /// <summary>
    /// Mindbody class, visit and appointment times are the studio's wall-clock time without an offset. The SDK
    /// attaches an offset of its own choosing; only the wall-clock reading is trusted, and the studio's real
    /// offset for that moment is attached here.
    /// </summary>
    public static DateTimeOffset WithSiteOffset(DateTimeOffset sdkValue, TimeZoneInfo site) =>
        WithSiteOffset(sdkValue.DateTime, site);

    public static DateTimeOffset WithSiteOffset(DateTime wall, TimeZoneInfo site)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, site.GetUtcOffset(wall));
    }

    /// <summary>
    /// The SDK always sends a date-time as UTC, and Mindbody turns it back into studio time before it reads the
    /// date. So a day is sent as that day's studio-local noon: it reads as the same day on both sides of the wire.
    /// </summary>
    public static DateTimeOffset DayParam(DateOnly day, TimeZoneInfo site) =>
        WithSiteOffset(day.ToDateTime(new TimeOnly(12, 0)), site);

    /// <summary>
    /// A session's start or end as it is booked: Mindbody reads the date and time of day of what it is sent and
    /// ignores the offset (proved against the sandbox), so the studio's wall-clock reading travels as written.
    /// </summary>
    public static DateTimeOffset WallClockForBooking(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    public async Task<DateOnly> SiteToday(CancellationToken ct) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), await GetSiteTimeZone(ct)).DateTime);
}
