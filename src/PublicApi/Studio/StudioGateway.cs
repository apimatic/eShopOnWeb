using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Per-request time budget: one token bounds every SDK call a request makes.</summary>
public sealed class StudioCall : IDisposable
{
    /// <summary>Whole-request budget (the SDK's own timeout is per attempt).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(8);

    private readonly CancellationTokenSource _budget;

    public StudioCall(CancellationToken requestAborted)
    {
        Caller = requestAborted;
        _budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        _budget.CancelAfter(Budget);
    }

    /// <summary>Cancelled when the budget expires or the caller goes away.</summary>
    public CancellationToken Ct => _budget.Token;

    public CancellationToken Caller { get; }

    /// <summary>A fresh short window (still tied to the caller) to settle a write whose outcome is unknown.</summary>
    public CancellationTokenSource NewReconcileWindow()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Caller);
        cts.CancelAfter(ReconcileBudget);
        return cts;
    }

    public void Dispose() => _budget.Dispose();
}

/// <summary>
/// Fronts the SDK: attaches the staff token (replaying once on 401), translates every SDK failure into a
/// <see cref="StudioException"/> with a caller-safe status/reason, and flags unknown write outcomes.
/// </summary>
public sealed class StudioGateway
{
    private readonly StudioStaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, MindbodySettings settings, StudioStaffTokenProvider tokens,
        StudioSiteClock clock, ILogger<StudioGateway> logger)
    {
        Client = client;
        Settings = settings;
        _tokens = tokens;
        Clock = clock;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public MindbodySettings Settings { get; }
    public StudioSiteClock Clock { get; }
    public string SiteId => Settings.SiteId;

    /// <summary>The SDK must not resend a write by itself; this application owns re-sends.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>A call that needs no staff token.</summary>
    public async Task<T> Read<T>(StudioCall call, Func<CancellationToken, Task<T>> f)
    {
        try
        {
            return await f(call.Ct);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, call);
        }
    }

    /// <summary>A call that needs the staff token. A 401 drops the token and replays once.</summary>
    public async Task<T> Staff<T>(StudioCall call, Func<string, CancellationToken, Task<T>> f, bool write = false)
    {
        string token = string.Empty;
        try
        {
            token = await _tokens.GetAsync(call.Ct);
            try
            {
                return await f(token, call.Ct);
            }
            catch (ApiException ex) when (ex is not ResponseDeserializationException && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Mindbody refused the staff token (401); issuing a new one and replaying once");
                _tokens.Invalidate(token);
                token = await _tokens.GetAsync(call.Ct);
                return await f(token, call.Ct);
            }
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            if (write && IsUnknownOutcome(ex, call))
            {
                _logger.LogWarning(ex, "Mindbody write outcome unknown ({Type})", ex.GetType().Name);
                throw new StudioUnknownOutcomeException(ex);
            }
            throw Translate(ex, call);
        }
    }

    private static bool IsUnknownOutcome(Exception ex, StudioCall call) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300)
        || (ex is OperationCanceledException && !call.Caller.IsCancellationRequested);

    /// <summary>One mapping from SDK failure kind to caller-facing status, used everywhere.</summary>
    public StudioException Translate(Exception ex, StudioCall call)
    {
        switch (ex)
        {
            case OperationCanceledException when call.Caller.IsCancellationRequested:
                return new StudioException(499, "The request was cancelled.", ex);
            case OperationCanceledException:
                _logger.LogWarning("Mindbody request budget exceeded");
                return new StudioException(504, "The studio did not answer in time.", ex);
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody answered with an unreadable body (HTTP {Status})", (int)rde.StatusCode);
                return new StudioException(502, "The studio returned a response that could not be processed.", ex);
            case ApiException api:
            {
                var (code, reason) = ReadError(api);
                _logger.LogWarning("Mindbody error HTTP {Status} code={Code} reason={Reason}", (int)api.StatusCode, code, reason);
                var status = (int)api.StatusCode;
                if (status is 401 or 403)
                    return new StudioException(502, "The studio is unavailable.", ex);
                if (status == 429)
                    return new StudioException(503, "The studio is busy; try again shortly.", ex);
                if (status is >= 400 and < 500)
                    return new StudioException(status == 404 ? 404 : status == 409 || status == 422 ? status : 400,
                        string.IsNullOrWhiteSpace(code) ? "The studio refused the request." : $"The studio refused the request: {code}.", ex);
                return new StudioException(502, "The studio is unavailable.", ex);
            }
            case SdkTimeoutException:
                return new StudioException(504, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable");
                return new StudioException(502, "The studio is unavailable.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody");
                return new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    /// <summary>The provider's own error code and message (never echoed raw to the shopper beyond the code).</summary>
    public static (string? Code, string? Message) ReadError(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
        {
            try
            {
                var model = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                return (model?.Error?.Code, model?.Error?.Message);
            }
            catch
            {
                return (null, null);
            }
        }
        return (null, null);
    }
}
