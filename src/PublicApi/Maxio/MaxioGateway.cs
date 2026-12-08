using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place Maxio calls pass through: deadline, write-retry policy, claims, and the single
/// failure ladder that turns SDK exceptions into <see cref="MaxioBillingException"/>.
/// </summary>
public class MaxioGateway
{
    public static readonly TimeSpan ShortBudget = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan LongBudget = TimeSpan.FromSeconds(90);

    private readonly IMaxioOperationClaimStore _claims;
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, IMaxioOperationClaimStore claims, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _claims = claims;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>Bounds a whole handler by one deadline, linked to the caller's cancellation.</summary>
    public async Task<T> Bounded<T>(TimeSpan budget, CancellationToken caller, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new MaxioBillingException((int)HttpStatusCode.GatewayTimeout, "The billing service timed out.");
        }
    }

    /// <summary>A read: the SDK's default retries apply.</summary>
    public async Task<T> Read<T>(Func<RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try { return await call(new RequestOptions(), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Translate(ex, write: false); }
    }

    /// <summary>
    /// A write: the SDK never resends it (MaxRetries = 0). <paramref name="reason"/> reads the typed
    /// Case A error body inside this catch, where the concrete error type is known.
    /// </summary>
    public async Task<T> Write<T, TError>(Func<RequestOptions, CancellationToken, Task<T>> call, Func<TError, string?> reason, CancellationToken ct)
        where TError : ApiError
    {
        try { return await call(new RequestOptions { MaxRetries = 0 }, ct); }
        catch (ApiException<TError> ex)
        {
            var text = reason(ex.Error);
            _logger.LogWarning("Maxio rejected a write with HTTP {Status}", (int)ex.StatusCode);
            throw Map((int)ex.StatusCode, text, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Translate(ex, write: true); }
    }

    /// <summary>
    /// A write whose outcome can be unknown (timeout, dropped connection, unreadable 2xx). When that
    /// happens, <paramref name="settle"/> re-reads Maxio: it returns the result when the effect is
    /// confirmed, or null when it is shown absent.
    /// </summary>
    public async Task<T> WriteSettled<T, TError>(Func<RequestOptions, CancellationToken, Task<T>> call, Func<TError, string?> reason,
        Func<CancellationToken, Task<T?>> settle, CancellationToken ct)
        where TError : ApiError
        where T : class
    {
        try
        {
            return await Write(call, reason, ct);
        }
        catch (MaxioBillingException ex) when (ex.OutcomeUnknown)
        {
            _logger.LogWarning("Maxio write outcome unknown (HTTP {Status}); re-reading to settle it", ex.StatusCode);
            T? settled;
            try { settled = await settle(ct); }
            catch (Exception inner) when (inner is not OperationCanceledException)
            {
                throw new MaxioBillingException(502, "The billing service did not confirm the change; its outcome is unknown. Check before retrying.", true, ex);
            }
            if (settled is not null) return settled;
            throw new MaxioBillingException(502, "The billing service did not apply the change; it is safe to retry.", false, ex);
        }
    }

    /// <summary>Claim, run, release. A second caller holding the same key gets 409.</summary>
    public async Task<T> Claimed<T>(string key, CancellationToken ct, Func<Task<T>> work)
    {
        if (!await _claims.TryClaimAsync(key, ct))
            throw new MaxioBillingException(409, "The same operation is already in progress.");
        try { return await work(); }
        finally { await _claims.ReleaseAsync(key, CancellationToken.None); }
    }

    public static string Reasons(IEnumerable<string>? errors) =>
        errors is null ? string.Empty : string.Join("; ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));

    private MaxioBillingException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case MaxioBillingException m:
                return m;
            case ApiException api:
                var status = (int)api.StatusCode;
                if (status is >= 200 and < 300)
                {
                    _logger.LogError("Maxio answered {Status} with an unreadable body", status);
                    return new MaxioBillingException(502, "The billing service sent a response that could not be read.", write, ex);
                }
                _logger.LogWarning("Maxio answered HTTP {Status}", status);
                return Map(status, null, ex);
            case SdkTimeoutException:
                _logger.LogError("Maxio call timed out");
                return new MaxioBillingException(504, "The billing service timed out.", write, ex);
            case SdkConnectionException:
                _logger.LogError("Maxio unreachable");
                return new MaxioBillingException(502, "The billing service is unreachable.", write, ex);
            case AuthSchemeException:
                _logger.LogError("Maxio credentials missing or not applicable");
                return new MaxioBillingException(502, "The billing service is unavailable.", false, ex);
            default:
                return new MaxioBillingException(502, "The billing service failed unexpectedly.", false, ex);
        }
    }

    private static MaxioBillingException Map(int status, string? reason, Exception inner)
    {
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        return status switch
        {
            404 => new MaxioBillingException(404, reason ?? "Not found.", false, inner),
            400 => new MaxioBillingException(400, reason ?? "The billing service rejected the request.", false, inner),
            409 => new MaxioBillingException(409, reason ?? "Conflict with the current billing state.", false, inner),
            422 => new MaxioBillingException(422, reason ?? "The billing service refused the request.", false, inner),
            401 or 403 => new MaxioBillingException(502, "The billing service is unavailable.", false, inner),
            429 => new MaxioBillingException(503, "The billing service is busy; try again later.", false, inner),
            _ => new MaxioBillingException(502, "The billing service failed.", false, inner),
        };
    }
}
