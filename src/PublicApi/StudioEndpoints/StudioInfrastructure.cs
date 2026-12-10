using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using IssueTokenRequest = MindbodyPublicApi.Requests.UserToken.IssueTokenRequest;
using GetSitesOperationRequest = MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The Mindbody settings, bound from the "Mindbody:" configuration section.</summary>
public sealed class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    public int SiteIdNumber => int.Parse(SiteId!, CultureInfo.InvariantCulture);

    /// <summary>Throws (so the host refuses to start) when a required value is missing or blank.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets or your secret store.");
        if (!int.TryParse(SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException("Mindbody:SiteId must be a number.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Mindbody:BaseUrl must be an absolute http(s) address when set.");
    }
}

/// <summary>An answer the studio endpoints give to the caller: a 4xx (or 5xx for our side) with a reason.</summary>
public sealed class StudioException : Exception
{
    public int Status { get; }
    public string Reason { get; }

    public StudioException(int status, string reason, string message) : base(message)
    {
        Status = status;
        Reason = reason;
    }
}

public static class StudioResults
{
    /// <summary>Runs a handler and turns every failure into a JSON answer; nothing reaches the exception middleware.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// One total budget for the whole request, so the app gets an answer before it resends. A read also stops when the
    /// caller hangs up; a write runs on the budget alone so a hang-up never cuts it after the studio may have acted.
    /// </summary>
    public static async Task<IResult> Run(ILogger logger, HttpContext http, bool write, Func<CancellationToken, Task<IResult>> handler)
    {
        try
        {
            using var cts = write
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            cts.CancelAfter(Budget);
            return await handler(cts.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var e = Translate(ex, logger);
            return Error(e.Status, e.Reason, e.Message);
        }
    }

    public static IResult Error(int status, string reason, string message) =>
        Results.Json(new { statusCode = status, reason, message }, statusCode: status);

    public static StudioException Translate(Exception ex, ILogger logger)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
            {
                var (code, message) = ReadError(api.Error);
                var status = (int)api.StatusCode;
                logger.LogWarning("Mindbody refused a call: HTTP {Status} {Code} {Message}", status, code, message);
                if (status is 401 or 403)
                    return new StudioException(502, "studio_unavailable", "The studio service is temporarily unavailable.");
                if (status == 429)
                    return new StudioException(503, "studio_busy", "The studio service is busy, try again shortly.");
                if (status >= 500)
                    return new StudioException(502, "studio_unavailable", "The studio service is temporarily unavailable.");
                var text = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message;
                if (status == 404)
                    return new StudioException(404, "not_found", text);
                var conflict = status == 409 ||
                    (message?.Contains("already", StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (message?.Contains("full", StringComparison.OrdinalIgnoreCase) ?? false);
                return conflict
                    ? new StudioException(409, string.IsNullOrWhiteSpace(code) ? "conflict" : code!, text)
                    : new StudioException(422, string.IsNullOrWhiteSpace(code) ? "studio_refused" : code!, text);
            }
            case ResponseDeserializationException rde:
                logger.LogError(rde, "Mindbody answered with an unreadable body (HTTP {Status})", (int)rde.StatusCode);
                return new StudioException(502, "studio_bad_response", "The studio service returned a response that could not be processed.");
            case ApiException api2:
                logger.LogError(api2, "Mindbody call failed with HTTP {Status}", (int)api2.StatusCode);
                return new StudioException(502, "studio_unavailable", "The studio service is temporarily unavailable.");
            case SdkTimeoutException to:
                logger.LogError(to, "Mindbody call timed out");
                return new StudioException(504, "studio_timeout", "The studio service did not answer in time.");
            case SdkConnectionException cx:
                logger.LogError(cx, "Mindbody unreachable");
                return new StudioException(503, "studio_unreachable", "The studio service could not be reached.");
            case AuthSchemeException ax:
                logger.LogError(ax, "Mindbody credentials missing or not applicable");
                return new StudioException(502, "studio_unavailable", "The studio service is temporarily unavailable.");
            case OperationCanceledException:
                return new StudioException(503, "studio_timeout", "The request took too long, try again.");
            default:
                logger.LogError(ex, "Unexpected failure in a studio endpoint");
                return new StudioException(500, "unexpected_error", "Unexpected error.");
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                string? Get(string n) => err.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (Get("Code"), Get("Message"));
            }
        }
        catch (JsonException) { }
        return (null, null);
    }
}

public static class StudioRegistration
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();

        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);
        services.AddMindbodyPublicApiClient(o =>
            {
                o.ApiKey = settings.ApiKey;
                o.Timeout = TimeSpan.FromSeconds(8);                // per attempt
                o.Retry = new RetryOptions { MaxRetries = 1 };       // reads; writes override per call
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    o.Server.Default.Production.BaseUrl = settings.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<Converge>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

/// <summary>Issues and caches the studio staff user token; re-issues it before it expires so weeks of uptime keep working.</summary>
public sealed class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;
    private DateTimeOffset _retryNotBefore;

    public StaffTokenProvider(MindbodyPublicApiClient client, MindbodySettings settings, TimeProvider clock)
    {
        _client = client;
        _settings = settings;
        _clock = clock;
    }

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var t = _token;
        if (t is not null && _clock.GetUtcNow() < _expires - Margin) return t;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _clock.GetUtcNow() < _expires - Margin) return _token;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, new RequestOptions { MaxRetries = 0 }, ct);
            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(502, "studio_unavailable", "The studio service is temporarily unavailable.");
            _token = response.AccessToken;
            _expires = response.Expires ?? _clock.GetUtcNow().AddHours(1);
            return _token;
        }
        finally { _gate.Release(); }
    }

    public void Invalidate(string token)
    {
        if (_token == token) _token = null;
    }
}

/// <summary>Makes every Mindbody call with a fresh staff token and the right retry policy for reads and writes.</summary>
public sealed class StudioGateway
{
    public static readonly RequestOptions ReadOptions = new() { MaxRetries = 1 };
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings,
        TimeProvider clock, ILogger<StudioGateway> logger)
    {
        Client = client;
        Tokens = tokens;
        Settings = settings;
        Clock = clock;
        Logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public StaffTokenProvider Tokens { get; }
    public MindbodySettings Settings { get; }
    public TimeProvider Clock { get; }
    public ILogger Logger { get; }
    public string SiteId => Settings.SiteId!;

    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneFetched;
    private string? _zoneId;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);

    /// <summary>Calls Mindbody with the staff token; an expired token (401/403) is dropped and the call repeated once.</summary>
    public async Task<T> Call<T>(bool write, Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var options = write ? WriteOptions : ReadOptions;
        var token = await Tokens.GetAsync(ct);
        try
        {
            return await call(token, options, ct);
        }
        catch (ApiException ex) when ((int)ex.StatusCode is 401 or 403 && ex is not ResponseDeserializationException)
        {
            Tokens.Invalidate(token);
            token = await Tokens.GetAsync(ct);
            return await call(token, options, ct);
        }
    }

    /// <summary>The studio's time zone, re-read every few hours so a change is picked up without a restart.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && Clock.GetUtcNow() - _zoneFetched < TimeSpan.FromHours(6)) return _zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && Clock.GetUtcNow() - _zoneFetched < TimeSpan.FromHours(6)) return _zone;
            var response = await Call(false, (t, o, c) => Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = t,
                RequestSiteIds = new[] { Settings.SiteIdNumber },
            }, new RequestOptions
            {
                MaxRetries = o.MaxRetries,
                // GetSites' request record has no site member, yet the studio must be told which site the token is for.
                Headers = new[] { new HeaderParam("SiteId", SiteId) },
            }, c), ct);
            var id = response.Sites?.FirstOrDefault(s => s.Id == Settings.SiteIdNumber)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
            TimeZoneInfo? zone = null;
            if (!string.IsNullOrWhiteSpace(id))
            {
                try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
                {
                    if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
                    {
                        try { zone = TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
                    }
                }
            }
            if (zone is null)
            {
                Logger.LogError("The studio's time zone {Zone} cannot be resolved", id);
                throw new StudioException(503, "studio_time_zone_unavailable", "The studio's time zone is not available.");
            }
            _zone = zone;
            _zoneId = id;
            _zoneFetched = Clock.GetUtcNow();
            return zone;
        }
        finally { _zoneGate.Release(); }
    }

    /// <summary>Reads every page of a list; a list that cannot be read to its end is a 503, never a short answer.</summary>
    public static async Task<(List<TItem> Items, bool Complete, int Total, int NextOffset)> ReadPages<TItem>(
        Func<int, CancellationToken, Task<(IReadOnlyList<TItem>? Items, PaginationResponse? Page)>> fetch,
        int maxPages, CancellationToken ct)
    {
        var all = new List<TItem>();
        var offset = 0;
        var total = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, p) = await fetch(offset, ct);
            var n = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = p?.TotalResults ?? all.Count;
            offset += Math.Max(p?.PageSize ?? n, n);
            if (n == 0 || offset >= total) return (all, true, total, offset);
        }
        return (all, false, total, offset);
    }

    public static async Task<List<TItem>> ReadAllForLookup<TItem>(
        Func<int, CancellationToken, Task<(IReadOnlyList<TItem>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var (items, complete, _, _) = await ReadPages(fetch, 30, ct);
        if (!complete)
            throw new StudioException(503, "lookup_incomplete", "The studio data could not be read completely, try again.");
        return items;
    }
}

/// <summary>
/// Settles one intent against the provider's own record: callers of one key take turns inside the process,
/// a record found is the success, otherwise the write runs, and a refusal or a dropped call is settled by looking again.
/// Nothing is stored that could outlive the request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, (SemaphoreSlim Turn, int Users)> _turns = new();
    private readonly object _lock = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        SemaphoreSlim turn;
        lock (_lock)
        {
            var e = _turns.TryGetValue(key, out var cur) ? cur : (new SemaphoreSlim(1, 1), 0);
            _turns[key] = (e.Item1, e.Item2 + 1);
            turn = e.Item1;
        }
        try
        {
            await turn.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is SdkConnectionException or ApiException || (ex is StudioException { Status: 409 }))
                {
                    // The call may have landed (dropped connection, timeout, "already booked"): look again on a short grace budget.
                    using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    if (await find(grace.Token) is { } landed) return landed;
                    throw;
                }
            }
            finally { turn.Release(); }
        }
        finally
        {
            lock (_lock)
            {
                if (_turns.TryGetValue(key, out var cur))
                {
                    if (cur.Users <= 1) _turns.TryRemove(key, out _);
                    else _turns[key] = (cur.Turn, cur.Users - 1);
                }
            }
        }
    }
}
