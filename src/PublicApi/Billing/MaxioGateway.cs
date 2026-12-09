using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place where calls to Maxio are bounded and where SDK failures become the app's
/// <see cref="BillingException"/> (4xx for what the caller can fix, 5xx for what they cannot).
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>
    /// Runs a block of Maxio calls under one whole-call budget linked to the caller's token.
    /// For a write whose outcome can be unknown (connection lost, timeout, unreadable answer),
    /// <paramref name="reconcile"/> re-reads Maxio; a non-null result is what the write produced.
    /// </summary>
    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null) where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await Unknown("Maxio did not answer in time", reconcile, ct, null);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode is >= 200 and < 300)
                return await Unknown("Maxio's answer could not be read", reconcile, ct, ex);
            throw Translate(ex, "Maxio rejected the request");
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate(ex, Raw(ex.Error));
        }
        catch (ApiException ex)
        {
            throw Translate(ex, "Maxio rejected the request");
        }
        catch (SdkConnectionException ex)
        {
            return await Unknown("Maxio could not be reached", reconcile, ct, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were rejected");
            throw new BillingException(502, "Billing system is unavailable.", ex);
        }
    }

    /// <summary>For a Case-B operation (no typed error body).</summary>
    public Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null) where T : class => Run(call, ct, reconcile);

    /// <summary>For a Case-A operation: reads the typed error body where its type is known.</summary>
    public Task<T> Call<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string> describe,
        CancellationToken ct, Func<CancellationToken, Task<T?>>? reconcile = null)
        where T : class where TError : ApiError
    {
        return Run(async token =>
        {
            try
            {
                return await call(token);
            }
            catch (ApiException<TError> ex)
            {
                string reason;
                try { reason = describe(ex.Error); }
                catch (Exception) { reason = "Maxio rejected the request"; }
                throw Translate(ex, reason);
            }
        }, ct, reconcile);
    }

    private async Task<T> Unknown<T>(string what, Func<CancellationToken, Task<T?>>? reconcile,
        CancellationToken ct, Exception? inner) where T : class
    {
        _logger.LogError(inner, "{What}; the outcome of the call is unknown", what);
        if (reconcile != null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                var found = await reconcile(cts.Token);
                if (found != null)
                    return found;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Reconciliation after an unknown outcome failed");
            }
        }
        throw new BillingException(502, what + "; the outcome is unknown, check the current state before retrying.", inner);
    }

    private BillingException Translate(ApiException ex, string reason)
    {
        var status = (int)ex.StatusCode;
        if (status >= 500 || status is 401 or 403 or 429 or 408)
        {
            _logger.LogError("Maxio answered {Status} for {Method}", status, ex.Method);
            return new BillingException(status == 429 ? 503 : 502, "Billing system is unavailable.", ex);
        }
        _logger.LogWarning("Maxio refused {Method} with {Status}: {Reason}", ex.Method, status, reason);
        var mapped = status is 404 or 409 or 422 or 400 ? status : 422;
        return new BillingException(mapped, reason, ex);
    }

    public static string Raw(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? "Maxio rejected the request" : Trim(text);
        }
        catch (Exception)
        {
            return "Maxio rejected the request";
        }
    }

    public static string Describe(ErrorListResponse1 body) => Trim(string.Join("; ", body.Errors));

    public static string Describe(ErrorArrayMapResponse1 body) =>
        body.Errors is null ? "Maxio rejected the request" : Trim(JsonSerializer.Serialize(body.Errors));

    public static string Describe(CustomerErrorResponse1 body) =>
        body.Errors is null ? "Maxio rejected the request" : Trim(JsonSerializer.Serialize(body.Errors));

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;
}
