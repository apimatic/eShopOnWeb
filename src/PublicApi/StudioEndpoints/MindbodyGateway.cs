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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the Mindbody SDK: supplies SiteId and the staff token on every call, bounds the whole
/// call with a total budget, and turns every SDK failure into a <see cref="StudioException"/> (a 4xx/5xx with a reason).
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time one app request may spend on Mindbody (each attempt is bounded separately by the client).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    /// <summary>Creates a deadline token: the budget, linked to the caller's token when one is given.</summary>
    public static CancellationTokenSource Deadline(CancellationToken linkTo = default)
    {
        var cts = linkTo.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(linkTo)
            : new CancellationTokenSource();
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Per-call options for writes: the SDK must not resend them; the app owns resend decisions.</summary>
    public static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    /// <summary>
    /// Runs a read. <paramref name="op"/> receives the staff token. A 401 drops the cached token and runs once more.
    /// </summary>
    public async Task<T> ReadAsync<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        try
        {
            return await WithTokenAsync(op, ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, ct);
        }
    }

    /// <summary>
    /// Runs a write once. Failures where the write may still have landed throw <see cref="UnknownOutcomeException"/>
    /// so the caller can re-read the provider's state and settle it.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        try
        {
            return await WithTokenAsync(op, ct);
        }
        catch (Exception ex) when (ex is SdkConnectionException
                                   || (ex is ResponseDeserializationException rde && IsSuccess(rde.StatusCode))
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new UnknownOutcomeException(ex);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // The budget ran out mid-write: the provider may have acted.
            throw new UnknownOutcomeException(ex);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, ct);
        }
    }

    private async Task<T> WithTokenAsync<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await op(token);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _tokens.Invalidate(token);
            _logger.LogWarning("Mindbody rejected the staff token (401); issuing a new one");
            var fresh = await _tokens.GetAsync(ct);
            return await op(fresh);
        }
    }

    private static bool IsSuccess(HttpStatusCode code) => (int)code is >= 200 and < 300;

    /// <summary>The provider's own error code and message from an error body, when it is the usual shape.</summary>
    public static (string? Code, string? Message) ReadError(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                var parsed = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                return (parsed?.Error?.Code, parsed?.Error?.Message);
            }
        }
        catch (Exception)
        {
            // an unreadable error body: status alone then
        }

        return (null, null);
    }

    public StudioException Translate(Exception ex, CancellationToken ct = default)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException api when api is not ResponseDeserializationException:
            {
                var (code, message) = ReadError(api);
                _logger.LogWarning("Mindbody answered {Status} code={Code} message={Message}", (int)api.StatusCode, code, message);
                var reason = string.IsNullOrWhiteSpace(message) ? $"The studio system refused the request ({(int)api.StatusCode})." : message!;
                if (code != null) reason = $"{code}: {reason}";
                var status = (int)api.StatusCode;
                if (status is 401 or 403)
                    return new StudioException(424, "The studio system rejected the application's staff login or permissions. " + reason, ex);
                if (status == 404) return new StudioException(404, reason, ex);
                if (status == 429) return new StudioException(503, "The studio system is busy; try again shortly.", ex, 5);
                if (status is >= 400 and < 500) return new StudioException(422, reason, ex);
                return new StudioException(503, "The studio system is unavailable; try again shortly.", ex, 5);
            }
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Mindbody response could not be read (status {Status})", (int)rde.StatusCode);
                return IsSuccess(rde.StatusCode)
                    ? new StudioException(503, "The studio system answered in a form that could not be read; try again shortly.", ex, 5)
                    : new StudioException(422, "The studio system refused the request.", ex);
            case SdkTimeoutException:
                return new StudioException(503, "The studio system did not answer in time; try again shortly.", ex, 5);
            case SdkConnectionException:
                return new StudioException(503, "The studio system could not be reached; try again shortly.", ex, 5);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API key is missing or unusable");
                return new StudioException(424, "The application's studio credentials are not usable.", ex);
            case OperationCanceledException:
                return new StudioException(503, "The studio system did not answer in time; try again shortly.", ex, 5);
            default:
                _logger.LogError(ex, "Unexpected failure talking to Mindbody");
                return new StudioException(503, "The studio system could not be used right now; try again shortly.", ex, 5);
        }
    }

    /// <summary>
    /// Pages a list read by offset/limit, up to <paramref name="maxPages"/>; says whether the result is complete.
    /// </summary>
    public static async Task<(List<TItem> Items, bool Complete, int? Total)> ReadPagesAsync<TItem>(
        Func<int, int, Task<(IReadOnlyList<TItem>? Items, int? Total)>> fetch, int maxPages, CancellationToken ct,
        int pageSize = 100)
    {
        var all = new List<TItem>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, t) = await fetch(page * pageSize, pageSize);
            total = t ?? total;
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            if (count == 0 || count < pageSize) return (all, true, total ?? all.Count);
            if (total.HasValue && all.Count >= total.Value) return (all, true, total);
        }

        return (all, false, total);
    }
}

/// <summary>A write whose outcome is unknown: it may or may not have reached the provider.</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The outcome of the write is unknown.", inner)
    {
    }
}
