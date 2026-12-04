using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place SDK failures become caller-facing statuses. Every Maxio call goes through here and
/// is bounded by one total budget (the per-attempt timeout is set on the client options).
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioAdvancedBillingClient Sdk { get; }

    public MaxioGateway(MaxioAdvancedBillingClient sdk, ILogger<MaxioGateway> logger)
    {
        Sdk = sdk;
        _logger = logger;
    }

    /// <summary>An operation that throws <see cref="RawError"/> (Case B).</summary>
    public Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync<T, ApiError>(operation, call, _ => null, ct);

    /// <summary>A Case A operation: <typeparamref name="TError"/> is the operation's own error type.</summary>
    public async Task<T> RunAsync<T, TError>(string operation, Func<CancellationToken, Task<T>> call,
        Func<TError, string?> describe, CancellationToken ct) where TError : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            throw Refused(operation, ex.StatusCode, describe(ex.Error), ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Refused(operation, ex.StatusCode, Truncate(ex.Error.ReadAsString()), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
            throw Refused(operation, ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Refused(operation, ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failed", operation);
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were not applied");
            throw new BillingException(502, "The billing credentials are not usable.", ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }

    /// <summary>
    /// A write whose connection may fail after Maxio acted: on a connection failure or timeout the
    /// outcome is settled by <paramref name="settle"/> (a re-read) before this returns.
    /// </summary>
    public async Task<T> WriteAsync<T, TError>(string operation, Func<CancellationToken, Task<T>> call,
        Func<TError, string?> describe, Func<CancellationToken, Task<T?>> settle, CancellationToken ct)
        where TError : ApiError where T : class
    {
        try
        {
            return await RunAsync(operation, call, describe, ct);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            T? settled = null;
            try
            {
                settled = await RunAsync<T?>(operation + " (re-read)", t => settle(t), ct);
            }
            catch (BillingException)
            {
                // the re-read failed too: the outcome stays unknown
            }
            if (settled != null) return settled;
            throw new BillingException(504, "The billing system did not confirm the request, so its outcome is unknown. Check the subscription before trying again.", ex);
        }
    }

    private BillingException Refused(string operation, HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        reason = string.IsNullOrWhiteSpace(reason) ? $"the billing system answered HTTP {code}" : reason;
        if (code >= 500 || code == 429)
        {
            _logger.LogError(inner, "Maxio {Operation} failed with HTTP {Status}", operation, code);
            return new BillingException(code == 429 ? 503 : 502, $"The billing system is unavailable ({reason}).", inner);
        }
        if (code is 401 or 403)
        {
            _logger.LogError(inner, "Maxio {Operation} rejected our credentials (HTTP {Status})", operation, code);
            return new BillingException(502, "The billing system rejected the application's credentials.", inner);
        }
        _logger.LogWarning("Maxio {Operation} refused the request with HTTP {Status}: {Reason}", operation, code, reason);
        return code switch
        {
            404 => new BillingException(404, $"Not found in the billing system: {reason}", inner),
            400 => new BillingException(400, $"The billing system refused the request: {reason}", inner),
            409 => new BillingException(409, $"The billing system refused the request: {reason}", inner),
            _ => new BillingException(422, $"The billing system refused the request: {reason}", inner),
        };
    }

    public static string? Json(object? body) => body == null ? null : Truncate(JsonSerializer.Serialize(body));

    private static string Truncate(string s) => s.Length <= 600 ? s : s[..600];
}
