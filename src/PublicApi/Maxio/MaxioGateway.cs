using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s (caller-safe reason + status) and
/// where every Maxio call gets its whole-call budget.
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

    /// <summary>A read: bounded by the budget and by the caller's cancellation. A Maxio 404 becomes 404.</summary>
    public Task<T> Read<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct,
        Func<Exception, string?>? describe = null, string notFound = "Not found.")
        => Run(call, ct, describe, notFound);

    /// <summary>A read where a Maxio 404 means "absent" (null).</summary>
    public async Task<T?> ReadOrNull<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct,
        Func<Exception, string?>? describe = null) where T : class
    {
        try { return await Run(call, ct, describe, "Not found."); }
        catch (BillingException ex) when (ex.StatusCode == 404 && !ex.OutcomeUnknown) { return null; }
    }

    /// <summary>A write: bounded by the budget only, so a caller hanging up never cuts a write the provider is carrying out.</summary>
    public Task<T> Write<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call,
        Func<Exception, string?>? describe = null, string notFound = "Not found.")
        => Run(call, CancellationToken.None, describe, notFound);

    private async Task<T> Run<T>(Func<MaxioAdvancedBillingClient, CancellationToken, Task<T>> call, CancellationToken ct,
        Func<Exception, string?>? describe, string notFound)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(Client, cts.Token);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException)
        {
            var status = (int)ex.StatusCode;
            var detail = describe?.Invoke(ex);
            _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, status, detail);
            if (status == 404) throw new BillingException(404, notFound, inner: ex);
            if (status == 401 || status == 403) throw new BillingException(502, "Billing provider unavailable.", inner: ex);
            if (status == 429) throw new BillingException(503, "Billing provider is busy, try again shortly.", true, ex);
            if (status >= 500) throw new BillingException(502, "Billing provider error.", true, ex);
            throw new BillingException(status == 409 ? 409 : 422, detail ?? $"Billing provider refused the request (HTTP {status}).", inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", status);
            if (status >= 200 && status < 300 || status >= 500)
                throw new BillingException(502, "Billing provider returned a response that could not be processed.", true, ex);
            throw new BillingException(status == 404 ? 404 : 422, status == 404 ? notFound : $"Billing provider refused the request (HTTP {status}).", inner: ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio unreachable or timed out");
            throw new BillingException(503, "Billing provider did not answer.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "Billing provider unavailable.", inner: ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(503, "Billing provider did not answer in time.", true);
        }
    }

    /// <summary>Joins an ErrorListResponse1 body into one reason, null when it carries none.</summary>
    public static string? Join(ErrorListResponse1? body)
        => body?.Errors is { Count: > 0 } e ? string.Join("; ", e) : null;
}
