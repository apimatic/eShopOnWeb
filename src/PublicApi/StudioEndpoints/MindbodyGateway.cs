using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that fronts the Mindbody SDK: it owns the staff token (issued once, refreshed before
/// expiry and after a 401/403), the total time budget of a call, and the translation of every SDK failure
/// into either a <see cref="StudioException"/> (the caller gets a 4xx/5xx with a reason) or, for a write whose
/// connection failed, a <see cref="MindbodyUnknownOutcomeException"/> that the caller settles by re-reading.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total budget for everything one endpoint does.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan SettleBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    /// <summary>The site id, read from the settings on every call.</summary>
    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Request options for a write: the application owns write retries, so the SDK never resends.</summary>
    public static RequestOptions NoRetry { get; } = new() { MaxRetries = 0 };

    /// <summary>
    /// Runs <paramref name="call"/> with a staff token under one total budget. A 401/403 (token dead or
    /// rotated) renews the token and replays the call once.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<string, CancellationToken, Task<T>> call, bool isWrite, CancellationToken requestAborted, bool settling = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(settling ? SettleBudget : CallBudget);
        try
        {
            string token = await GetTokenAsync(cts.Token);
            try
            {
                return await call(token, cts.Token);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Mindbody answered {Status} to a call made with the cached staff token; issuing a new token", (int)ex.StatusCode);
                Invalidate(token);
                string fresh = await GetTokenAsync(cts.Token);
                return await call(fresh, cts.Token);
            }
        }
        catch (Exception ex)
        {
            throw Translate(ex, isWrite, requestAborted);
        }
    }

    /// <summary>Walks pages of a list with a hard page cap; the result says whether it was cut short.</summary>
    public async Task<PagedResult<TItem>> ReadPagesAsync<TPage, TItem>(
        Func<string, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, PaginationResponse?> pagination,
        int maxPages,
        CancellationToken requestAborted,
        int limit = 100)
    {
        var all = new List<TItem>();
        int offset = 0;
        for (int page = 0; page < maxPages; page++)
        {
            int pageOffset = offset;
            TPage response = await RunAsync((token, ct) => fetch(token, limit, pageOffset, ct), false, requestAborted);
            var batch = items(response) ?? Array.Empty<TItem>();
            all.AddRange(batch);
            int? total = pagination(response)?.TotalResults;
            offset += batch.Count;
            if (batch.Count == 0 || (total.HasValue && offset >= total.Value))
            {
                return new PagedResult<TItem>(all, true, null, total ?? all.Count);
            }
        }

        return new PagedResult<TItem>(all, false, offset, null);
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is not null && _tokenExpires - DateTimeOffset.UtcNow > RefreshBefore)
        {
            return _token;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && _tokenExpires - DateTimeOffset.UtcNow > RefreshBefore)
            {
                return _token;
            }

            var s = _settings.CurrentValue;
            IssueResponse issued;
            try
            {
                issued = await _client.UserToken.IssueToken(new IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, NoRetry, ct);
            }
            catch (ApiException ex)
            {
                _logger.LogError("Mindbody refused to issue a staff token (HTTP {Status}); check {Section}:Username and {Section}:Password",
                    (int)ex.StatusCode, MindbodySettings.SectionName, MindbodySettings.SectionName);
                throw new StudioException(503, "studio_unavailable", "The studio system is not available right now.", 30, ex);
            }

            if (string.IsNullOrEmpty(issued.AccessToken))
            {
                throw new StudioException(503, "studio_unavailable", "The studio system is not available right now.", 30);
            }

            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? DateTimeOffset.UtcNow.AddHours(12);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void Invalidate(string used)
    {
        if (_token == used)
        {
            _token = null;
        }
    }

    private Exception Translate(Exception ex, bool isWrite, CancellationToken requestAborted)
    {
        switch (ex)
        {
            case StudioException:
            case MindbodyUnknownOutcomeException:
                return ex;
            case OperationCanceledException when requestAborted.IsCancellationRequested:
                return ex; // the caller went away; nothing to answer
            case OperationCanceledException:
            case SdkConnectionException: // includes SdkTimeoutException
                if (isWrite)
                {
                    return new MindbodyUnknownOutcomeException("The connection to Mindbody failed during a write.", ex);
                }

                _logger.LogWarning(ex, "Mindbody did not answer a read");
                return new StudioException(504, "studio_timeout", "The studio system did not answer in time. Try again.", 5, ex);
            case ResponseDeserializationException de when (int)de.StatusCode is >= 200 and < 300:
                if (isWrite)
                {
                    return new MindbodyUnknownOutcomeException("Mindbody answered a write with an unreadable body.", ex);
                }

                return new StudioException(502, "studio_bad_response", "The studio system sent an answer that could not be read.", null, ex);
            case ApiException api:
                return TranslateApi(api);
            case AuthSchemeException:
                _logger.LogError(ex, "The Mindbody credentials are missing or could not be applied");
                return new StudioException(503, "studio_unavailable", "The studio system is not available right now.", 30, ex);
            default:
                return ex;
        }
    }

    private Exception TranslateApi(ApiException api)
    {
        int status = (int)api.StatusCode;
        string? code = null, message = null;
        if (api is ApiException<RawError> raw)
        {
            try
            {
                var model = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                code = model?.Error?.Code;
                message = model?.Error?.Message;
            }
            catch (JsonException)
            {
                // a gateway can answer with HTML or text; the status is all we have
            }
        }

        _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}", status, code ?? "-");

        if (status is 401 or 403 or 429 or >= 500 || status < 400)
        {
            // our credentials, our quota or the provider's own failure: not the caller's fault
            return new StudioException(status == 429 ? 503 : 502, "studio_unavailable",
                "The studio system could not process the request right now.", status == 429 ? 10 : null, api);
        }

        string reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request (HTTP {status})." : message!;
        return new StudioException(status == 404 ? 404 : 409, "studio_refused", code is null ? reason : $"{reason} ({code})", null, api);
    }
}

public record PagedResult<T>(IReadOnlyList<T> Items, bool IsComplete, int? NextOffset, int? TotalResults);
