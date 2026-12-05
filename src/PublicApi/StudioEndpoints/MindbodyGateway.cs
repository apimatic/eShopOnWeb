using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the Mindbody SDK: holds the staff user token (re-issued before it expires, so a
/// process that runs for weeks keeps working), and turns SDK failures into <see cref="StudioException"/>s
/// with one mapping.
/// </summary>
public class MindbodyGateway
{
    private static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailedIssueBackoff = TimeSpan.FromSeconds(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private DateTimeOffset _issueFailedAt = DateTimeOffset.MinValue;
    private StudioException? _issueFailure;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger, TimeProvider? time = null)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public MindbodyPublicApiClient Sdk => _client;
    public string SiteId => _settings.SiteId;
    public int SiteIdNumber => int.Parse(_settings.SiteId);

    /// <summary>Per-call options for writes: the SDK must not resend a write; the app owns write retries.</summary>
    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    /// <summary>The staff token, issued once and shared; refreshed ahead of its expiry (single flight).</summary>
    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_token is { } cached && now < _tokenExpires - TokenMargin) return cached;

        await _tokenLock.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_token is { } again && now < _tokenExpires - TokenMargin) return again;
            if (_issueFailure is not null && now - _issueFailedAt < FailedIssueBackoff)
                throw _issueFailure;

            try
            {
                var response = await _client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = _settings.SiteId,
                    Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
                }, NoRetry, ct);
                if (string.IsNullOrEmpty(response.AccessToken))
                    throw new StudioException(502, "provider_unavailable", "The studio system did not issue a token.");
                _token = response.AccessToken;
                // Expires is UTC; fall back to a conservative lifetime if absent.
                _tokenExpires = response.Expires ?? now.AddHours(1);
                _issueFailure = null;
                _logger.LogInformation("Mindbody staff token issued; expires {Expires}", _tokenExpires);
                return _token;
            }
            catch (StudioException ex)
            {
                _issueFailure = ex; _issueFailedAt = now; throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = Translate(ex, "IssueToken");
                _issueFailure = mapped; _issueFailedAt = now;
                throw mapped;
            }
        }
        finally { _tokenLock.Release(); }
    }

    private void InvalidateToken(string token)
    {
        if (_token == token) _token = null;
    }

    /// <summary>Runs a read. A 401 for our token drops it and retries the read once.</summary>
    public async Task<T> ReadAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try { return await call(token, ct); }
            catch (ApiException ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                InvalidateToken(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
            {
                throw Translate(ex, operation);
            }
        }
    }

    /// <summary>Runs a write once. A connection failure is reported as an unknown outcome for the caller to settle.</summary>
    public async Task<T> WriteAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try { return await call(token, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
        {
            if (ex is ApiException { StatusCode: HttpStatusCode.Unauthorized }) InvalidateToken(token);
            throw Translate(ex, operation);
        }
    }

    /// <summary>Reads every page of a list; reports whether the cap cut it short.</summary>
    public async Task<(List<TItem> Items, int? Total, bool Truncated)> ReadAllPagesAsync<TPage, TItem>(
        string operation, Func<string, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items, Func<TPage, PaginationResponse?> pagination,
        int pageSize, int maxPages, CancellationToken ct)
    {
        var all = new List<TItem>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var offset = page * pageSize;
            var response = await ReadAsync(operation, (t, c) => fetch(t, pageSize, offset, c), ct);
            var list = items(response);
            if (list is not null) all.AddRange(list);
            total = pagination(response)?.TotalResults ?? total;
            var got = list?.Count ?? 0;
            if (got == 0 || got < pageSize) return (all, total, false);
            if (total is int t && offset + got >= t) return (all, total, false);
        }
        return (all, total, true);
    }

    private StudioException Translate(Exception ex, string operation)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, SafeRead(api.Error), operation, api);
            case ApiException<IssueTokenError> api:
                _logger.LogError("Mindbody {Operation} refused: HTTP {Status}", operation, (int)api.StatusCode);
                return new StudioException(502, "provider_unavailable", "The studio system is not available right now.", ex);
            case ApiException api: // includes ResponseDeserializationException
                _logger.LogError(ex, "Mindbody {Operation} returned an unreadable answer (HTTP {Status})", operation, (int)api.StatusCode);
                return Make(IsWrite(operation) && (int)api.StatusCode is >= 200 and < 300, 502, "provider_unreadable",
                    "The studio system gave an answer that could not be read.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Mindbody {Operation} timed out", operation);
                return Make(IsWrite(operation), 504, "provider_timeout", "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody {Operation} could not be reached", operation);
                return Make(IsWrite(operation), 503, "provider_unreachable", "The studio system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody {Operation}: credentials are missing or not accepted", operation);
                return new StudioException(502, "provider_unavailable", "The studio system is not available right now.", ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed", operation);
                return new StudioException(502, "provider_unavailable", "The studio system is not available right now.", ex);
        }
    }

    private static StudioException Make(bool unknownOutcome, int status, string code, string reason, Exception inner) =>
        unknownOutcome ? new StudioOutcomeUnknownException(status, code, reason, inner) : new StudioException(status, code, reason, inner);

    private static string SafeRead(RawError error)
    {
        try { return error.ReadAsString(); } catch (Exception) { return string.Empty; }
    }

    private static bool IsWrite(string operation) =>
        operation is "AddClient" or "AddClientToClass" or "AddAppointment" or "UpdateAppointment" or "RemoveClientFromClass";

    private StudioException FromStatus(HttpStatusCode status, string body, string operation, Exception inner)
    {
        string? code = null, message = null;
        try
        {
            var model = System.Text.Json.JsonSerializer.Deserialize<ApiErrorResponseModel>(body);
            code = model?.Error?.Code; message = model?.Error?.Message;
        }
        catch (System.Text.Json.JsonException) { /* body was not the documented shape */ }
        var s = (int)status;
        _logger.LogWarning("Mindbody {Operation} refused: HTTP {Status} code {Code} reason {Reason}", operation, s, code, message);

        // 401/403/429 and 5xx concern OUR credentials, quota or the provider, not something the caller did.
        if (s is 401 or 403) return new StudioException(502, "provider_unavailable", "The studio system is not available right now.", inner);
        if (s == 429) return new StudioException(503, "provider_busy", "The studio system is busy, try again shortly.", inner);
        if (s >= 500 && IsWrite(operation)) return new StudioOutcomeUnknownException(502, "provider_unavailable", "The studio system is not available right now.", inner);
        if (s >= 500) return new StudioException(502, "provider_unavailable", "The studio system is not available right now.", inner);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!;
        var http = s switch { 404 => 404, 409 => 409, _ => 400 };
        return new StudioException(http, string.IsNullOrWhiteSpace(code) ? "studio_refused" : code!, reason, inner);
    }
}
