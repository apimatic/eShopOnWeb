using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place the Mindbody SDK is called from: owns the staff user token (issued, cached, refreshed before it
/// expires and on an authentication failure), the whole-call time budget, paging to the end of a list and the
/// translation of every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 200;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiry;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Runs one SDK call with the staff token. Writes pass <paramref name="write"/> = true.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        // A write is never abandoned half-way because the shopper's app gave up waiting: its claim must be settled.
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            var token = await GetTokenAsync(cts.Token);
            try
            {
                return await call(token, cts.Token);
            }
            catch (ApiException ex) when ((int)ex.StatusCode is 401 or 403)
            {
                // The staff token may have been revoked or expired early: a refused request was not processed,
                // so issue a new token once and repeat the call.
                _logger.LogWarning("Mindbody answered {Status}; refreshing the staff token and retrying once.", (int)ex.StatusCode);
                await InvalidateAsync(token, cts.Token);
                token = await GetTokenAsync(cts.Token);
                return await call(token, cts.Token);
            }
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, write, ct);
        }
    }

    /// <summary>Reads every page of a list; fails (502) rather than return a partial list.</summary>
    public async Task<List<TItem>> ReadAllAsync<TItem>(
        Func<string, int, int, CancellationToken, Task<(IReadOnlyList<TItem>? Items, PaginationResponse? Page)>> readPage,
        CancellationToken ct)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var (items, p) = await CallAsync((token, c) => readPage(token, PageSize, o, c), ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += count;
            var total = p?.TotalResults;
            if (total is not null)
            {
                if (offset >= total.Value) return all;
                if (count == 0)
                    throw new StudioException(HttpStatusCode.BadGateway, "The studio returned an incomplete list; try again.");
            }
            else if (count < PageSize)
            {
                return all;
            }
        }
        throw new StudioException(HttpStatusCode.BadGateway, "The studio list is too long to read completely; try a narrower request.");
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpiry - TokenSafetyMargin)
                return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.");
                _token = response.AccessToken;
                _tokenExpiry = response.Expires ?? DateTimeOffset.UtcNow.AddMinutes(55);
                return _token;
            }
            catch (ApiException ex)
            {
                _logger.LogError("Mindbody refused the staff credentials (status {Status}); check the Mindbody:Username/Password settings.", (int)ex.StatusCode);
                throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task InvalidateAsync(string token, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token == token) _token = null;
        }
        finally { _tokenLock.Release(); }
    }

    private StudioException Translate(Exception ex, bool write, CancellationToken callerCt)
    {
        var correlation = Guid.NewGuid().ToString("N")[..8];
        switch (ex)
        {
            case OperationCanceledException when callerCt.IsCancellationRequested && !write:
                return new StudioException((HttpStatusCode)499, "Request cancelled.", ex);
            case SdkTimeoutException:
            case OperationCanceledException:
                _logger.LogError(ex, "Mindbody call timed out [{Correlation}]", correlation);
                return write
                    ? new StudioOutcomeUnknownException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", ex)
                    : new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody unreachable [{Correlation}]", correlation);
                return write
                    ? new StudioOutcomeUnknownException(HttpStatusCode.BadGateway, "The studio could not be reached.", ex)
                    : new StudioException(HttpStatusCode.BadGateway, "The studio could not be reached.", ex);
            case ApiException api:
            {
                var status = (int)api.StatusCode;
                var message = ProviderMessage(api);
                _logger.LogWarning("Mindbody answered {Status} [{Correlation}]: {Message}", status, correlation, message);
                if (api is ResponseDeserializationException && status is >= 200 and < 300)
                {
                    return write
                        ? new StudioOutcomeUnknownException(HttpStatusCode.BadGateway, "The studio's answer could not be read.", ex)
                        : new StudioException(HttpStatusCode.BadGateway, "The studio's answer could not be read.", ex);
                }
                if (status >= 500 || status == 429 || status == 401)
                {
                    var text = status == 429 ? "The studio is busy; try again shortly." : "The studio is temporarily unavailable.";
                    var code = status is 429 or 401 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway;
                    return write && status >= 500
                        ? new StudioOutcomeUnknownException(code, text, ex)
                        : new StudioException(code, text, ex);
                }
                var mapped = status is 404 or 409 ? (HttpStatusCode)status : (HttpStatusCode)422;
                return new StudioException(mapped, string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message, ex);
            }
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API key missing or rejected [{Correlation}]", correlation);
                return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected Mindbody failure [{Correlation}]", correlation);
                return new StudioException(HttpStatusCode.BadGateway, "The studio could not process the request.", ex);
        }
    }

    private static string ProviderMessage(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                var body = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                return body?.Error?.Message ?? string.Empty;
            }
        }
        catch (Exception)
        {
            // body was not the documented error shape; fall through
        }
        return string.Empty;
    }
}
