using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalErrorInfo(string Name, string Message, string DebugId, string? Issue)
{
    public static PayPalErrorInfo? From(PayPalServerSdk.Models.Error? e) =>
        e is null ? null : new(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);

    public static PayPalErrorInfo? From(PayPalServerSdk.Models.ErrorPaymentMethodTokens? e) =>
        e is null ? null : new(e.Name, e.Message, e.DebugId, e.Details?.FirstOrDefault()?.Issue);
}

/// <summary>The one place SDK failures become <see cref="PaymentException"/>s. Never logs request bodies.</summary>
public static class PayPalCall
{
    public static async Task<T> Run<T, TError>(ILogger log, string operation, Func<Task<T>> call, Func<TError, PayPalErrorInfo?> read)
        where TError : ApiError
    {
        try
        {
            var result = await call();
            log.LogInformation("PayPal {Operation} succeeded", operation);
            return result;
        }
        catch (ApiException<TError> ex)
        {
            var info = read(ex.Error);
            var status = (int)ex.StatusCode;
            log.LogWarning("PayPal {Operation} failed: HTTP {Status} {Name} {Issue} debug_id={DebugId}", operation, status, info?.Name, info?.Issue, info?.DebugId);
            throw Translate(operation, status, info, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            log.LogWarning("PayPal {Operation} returned an unreadable body: HTTP {Status}", operation, status);
            if (status is >= 200 and < 300)
                throw new PaymentException(502, $"PayPal {operation} returned a response that could not be read; the outcome is unknown, retry the same request.", "paypal_unknown_outcome", ex, outcomeUnknown: true, payPalStatus: status);
            throw Translate(operation, status, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            log.LogWarning("PayPal {Operation} got no usable answer ({Kind})", operation, ex.GetType().Name);
            throw new PaymentException(502, $"PayPal {operation} did not answer; the outcome is unknown, retry the same request.", "paypal_unknown_outcome", ex, outcomeUnknown: true);
        }
        catch (AuthSchemeException ex)
        {
            log.LogError(ex.InnerException, "PayPal credentials were not accepted during {Operation}", operation);
            throw new PaymentException(502, "The payment provider is unavailable (credentials not accepted).", "paypal_unavailable", ex);
        }
    }

    private static PaymentException Translate(string operation, int status, PayPalErrorInfo? info, Exception inner)
    {
        var detail = info is null
            ? $"HTTP {status}"
            : $"{info.Name}{(info.Issue is null ? "" : " / " + info.Issue)}: {info.Message} (debug_id {info.DebugId})";
        var message = $"PayPal rejected {operation}: {detail}";
        // 401/403 are OUR credentials or permissions and 429/5xx are PayPal's availability: not the caller's fault.
        var outStatus = status switch
        {
            400 => 400,
            404 => 404,
            409 => 409,
            422 => 422,
            401 or 403 => 502,
            429 => 503,
            >= 500 => 502,
            _ => 400
        };
        var code = info?.Issue?.ToLowerInvariant() ?? (outStatus >= 500 ? "paypal_unavailable" : "paypal_rejected");
        return new PaymentException(outStatus, message, code, inner, payPalStatus: status);
    }
}
