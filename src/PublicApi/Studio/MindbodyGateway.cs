using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to the Mindbody SDK client: it owns the staff user token (re-issued before it
/// expires, so the app keeps working for weeks), turns every SDK failure into one of our exception types and
/// pages list calls with a cap.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 20;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _options = options;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    /// <summary>The site id, read from configuration on every use (never the SDK's built-in default).</summary>
    public string SiteId => _options.CurrentValue.SiteId!;

    /// <summary>Header that selects the site on operations whose request record has no SiteId member.</summary>
    public RequestOptions SiteHeader() => new()
    {
        Headers = new[] { new HeaderParam("SiteId", SiteId) },
    };

    // ---------------------------------------------------------------- staff token

    private async Task<string> GetTokenAsync(CancellationToken ct, string? rejected = null)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (rejected is not null && _token == rejected)
            {
                _token = null;
            }
            if (_token is null || _tokenExpires - _time.GetUtcNow() < TokenRefreshMargin)
            {
                var o = _options.CurrentValue;
                try
                {
                    var issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                    {
                        SiteId = o.SiteId!,
                        Body = new IssueRequest { Username = o.Username, Password = o.Password },
                    }, new RequestOptions { MaxRetries = 1 }, ct);
                    if (string.IsNullOrEmpty(issued.AccessToken))
                    {
                        throw new StudioException(502, "studio_unavailable", "The studio system did not issue an access token.");
                    }
                    _token = issued.AccessToken;
                    _tokenExpires = issued.Expires ?? _time.GetUtcNow().AddHours(1);
                }
                catch (ApiException<IssueTokenError> ex)
                {
                    _logger.LogError("Mindbody IssueToken refused with HTTP {Status}", (int)ex.StatusCode);
                    throw new StudioException(502, "studio_unavailable", "The studio system rejected the app's credentials.");
                }
                catch (ApiException ex)
                {
                    _logger.LogError("Mindbody IssueToken failed with HTTP {Status}", (int)ex.StatusCode);
                    throw new StudioException(502, "studio_unavailable", "The studio system could not issue an access token.");
                }
                catch (SdkTimeoutException)
                {
                    throw new StudioException(504, "studio_timeout", "The studio system did not answer in time.");
                }
                catch (SdkConnectionException)
                {
                    throw new StudioException(502, "studio_unavailable", "The studio system is unreachable.");
                }
                catch (AuthSchemeException ex)
                {
                    _logger.LogError(ex, "Mindbody API key is missing or rejected");
                    throw new StudioException(502, "studio_unavailable", "The studio system is not configured correctly.");
                }
            }
            return _token!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---------------------------------------------------------------- calls

    /// <summary>A read: the SDK may resend it; a 401/403 re-issues the staff token once.</summary>
    public async Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(token, null, ct);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && ((int)ex.StatusCode == 401 || (int)ex.StatusCode == 403))
            {
                _logger.LogWarning("Mindbody answered HTTP {Status}; re-issuing the staff token once", (int)ex.StatusCode);
                token = await GetTokenAsync(ct, token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, ct, write: false);
            }
        }
    }

    /// <summary>
    /// A write: never resent by the SDK (the app owns reconciliation). A connection failure, timeout or
    /// unreadable 2xx throws <see cref="UnknownOutcomeException"/>; the caller settles it.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await call(token, new RequestOptions { MaxRetries = 0 }, ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, ct, write: true);
        }
    }

    private Exception Translate(Exception ex, CancellationToken ct, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                {
                    var status = (int)api.StatusCode;
                    string? code = null, reason = null, message = null;
                    try
                    {
                        var body = api.Error.ReadAsJson<ApiErrorResponseModel>();
                        code = body?.Error?.Code;
                        reason = body?.Error?.ReasonCode;
                        message = body?.Error?.Message;
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        // an error body that is not JSON: keep the status only
                    }
                    _logger.LogWarning("Mindbody refused {Method} {Path}: HTTP {Status} Code={Code} ReasonCode={ReasonCode}",
                        api.Method, api.RequestUri?.AbsolutePath, status, code, reason);
                    if (status == 401 || status == 403)
                    {
                        return new StudioException(502, "studio_unavailable", "The studio system rejected the app's access.");
                    }
                    if (status == 429 || status >= 500)
                    {
                        return new StudioException(status == 429 ? 503 : 502, "studio_unavailable", "The studio system is temporarily unavailable. Try again shortly.");
                    }
                    return new MindbodyRefusalException(status, code, reason, message ?? "refused");
                }
            case ResponseDeserializationException de:
                _logger.LogError("Mindbody answer could not be read: HTTP {Status} into {Target}", (int)de.StatusCode, de.TargetType.Name);
                if (write && (int)de.StatusCode >= 200 && (int)de.StatusCode < 300)
                {
                    return new UnknownOutcomeException("The studio's answer to a write could not be read.", de);
                }
                return new StudioException(502, "studio_unavailable", "The studio system sent an answer the app could not read.");
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody connection problem");
                if (write)
                {
                    return new UnknownOutcomeException("The connection to the studio system failed during a write.", ex);
                }
                return ex is SdkTimeoutException
                    ? new StudioException(504, "studio_timeout", "The studio system did not answer in time.")
                    : new StudioException(502, "studio_unavailable", "The studio system is unreachable.");
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return new StudioException(502, "studio_unavailable", "The studio system is not configured correctly.");
            case OperationCanceledException when ct.IsCancellationRequested:
                // Our own deadline (or the caller going away) fired.
                if (write)
                {
                    return new UnknownOutcomeException("The request deadline passed during a write.", ex);
                }
                return new StudioException(504, "studio_timeout", "The studio system did not answer in time.");
            default:
                return ex;
        }
    }

    // ---------------------------------------------------------------- paging

    /// <summary>
    /// Reads every page up to <see cref="MaxPages"/>. <c>Complete</c> is false when the cap stopped the walk
    /// before the end.
    /// </summary>
    public async Task<(List<T> Items, bool Complete)> ReadAllAsync<T>(
        Func<string, int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var i = 0; i < MaxPages; i++)
        {
            var current = offset;
            var (items, total) = await ReadAsync((token, ro, c) => page(token, current, PageSize, c), ct);
            var n = items?.Count ?? 0;
            if (n > 0) all.AddRange(items!);
            offset += n;
            if (n == 0 || (total is not null && offset >= total) || (total is null && n < PageSize))
            {
                return (all, true);
            }
        }
        _logger.LogWarning("Mindbody list stopped at the {MaxPages}-page cap", MaxPages);
        return (all, false);
    }
}
