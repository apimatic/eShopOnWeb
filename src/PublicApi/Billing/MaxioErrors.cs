using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place Maxio failures become the caller's status + reason.
/// Provider 4xx the caller can act on are passed through; our credentials/quota problems and
/// transport failures are 5xx; an unreadable body is never reported as a miss.
/// </summary>
public static class MaxioErrors
{
    public static async Task<T> Run<T>(Func<Task<T>> call, ILogger logger, string operation)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var detail = Describe(ex);
            var status = (int)ex.StatusCode;
            logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {Detail}", operation, status, detail);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
            if (status is 401 or 403)
                throw new BillingException(502, "The billing provider is unavailable.", ex);
            if (status == 429)
                throw new BillingException(503, "The billing provider is temporarily unavailable.", ex);
            if (status is >= 400 and < 500)
                throw new BillingException(status, detail, ex);
            throw new BillingException(502, "The billing provider failed to process the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, "The billing provider did not answer in time; the outcome is unknown.", ex);
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio {Operation} connection failure", operation);
            throw new BillingException(502, "The billing provider is unreachable; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio {Operation} credentials problem", operation);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) && b.Errors != null
                ? (b.Errors.TryGetListOfString(out var list) ? string.Join("; ", list) : "The customer details were rejected.")
                : null,
            ApiException<CreateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<UpdateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<PauseSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ResumeSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<ReactivateSubscriptionError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CreateProductFamilyError> e => List(e.Error.TryGetErrorListResponse1(out var b) ? b : null),
            ApiException<CancelSubscriptionError> e =>
                e.Error.TryGetCancelSubscriptionErrorResponse(out var c)
                    ? c.Match(onErrorListResponse1: l => List(l), onSingleErrorResponse1: s => s.Error, otherwise: _ => null)
                    : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null
                ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {kv.Value}"))
                : null,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text)
            ? $"The billing provider refused the request (HTTP {(int)ex.StatusCode})."
            : text!;
    }

    private static string? List(MaxioAdvancedBilling.Models.ErrorListResponse1? l) =>
        l == null ? null : string.Join("; ", l.Errors);

    private static string? Raw(RawError raw)
    {
        try { var s = raw.ReadAsString(); return s.Length > 500 ? s[..500] : s; }
        catch { return null; }
    }
}
