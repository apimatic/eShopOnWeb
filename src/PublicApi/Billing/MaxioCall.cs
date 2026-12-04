using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one catch ladder for every Maxio call: turns SDK failures into a <see cref="BillingException"/>
/// (a 4xx the caller can act on, or a 5xx when Maxio/the network is at fault).
/// </summary>
public static class MaxioCall
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    public static string? Join(ErrorListResponse1? list) =>
        list is null ? null : string.Join("; ", list.Errors);

    public static Task<T> Run<T>(ILogger logger, Func<CancellationToken, Task<T>> call) =>
        Run<T, ApiError>(logger, call, null);

    public static async Task<T> Run<T, TError>(ILogger logger, Func<CancellationToken, Task<T>> call, Func<TError, string?>? typed)
        where TError : ApiError
    {
        using var cts = new CancellationTokenSource(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            string? message = typed?.Invoke(ex.Error);
            if (message is null && ex.Error.TryGetRawError(out var raw)) message = Raw(raw);
            throw Map(logger, (int)ex.StatusCode, message, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(logger, (int)ex.StatusCode, Raw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the outcome is unknown (the call may have succeeded); otherwise only the detail was lost.
            logger.LogError(ex, "Maxio answered with a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            var status = (int)ex.StatusCode;
            throw status >= 200 && status < 300
                ? new BillingException(502, "Maxio answered but the answer could not be read.", ex) { OutcomeUnknown = true }
                : Map(logger, status, null, ex);
        }
        catch (ApiException ex)
        {
            throw Map(logger, (int)ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio did not answer in time");
            throw new BillingException(504, "Maxio did not answer in time.", ex) { OutcomeUnknown = true };
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Maxio could not be reached.", ex) { OutcomeUnknown = true };
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing system is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time.", ex) { OutcomeUnknown = true };
        }
    }

    private static string? Raw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) ? null : (s.Length > 400 ? s[..400] : s);
        }
        catch
        {
            return null;
        }
    }

    private static BillingException Map(ILogger logger, int status, string? message, Exception inner)
    {
        logger.LogWarning("Maxio answered HTTP {Status}: {Message}", status, message);
        var reason = message ?? "Maxio refused the request.";
        return status switch
        {
            404 => new BillingException(404, reason, inner),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", inner),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", inner),
            422 => new BillingException(422, reason, inner),
            >= 400 and < 500 => new BillingException(400, reason, inner),
            _ => new BillingException(502, "The billing system failed: " + reason, inner) { OutcomeUnknown = status >= 500 },
        };
    }
}
