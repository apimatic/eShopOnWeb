using System;
using System.Linq;
using System.Net;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// One mapping from a Maxio failure to the status and reason the caller sees.
/// </summary>
public static class SdkErrors
{
    /// <summary>Maxio answered with an error status. <paramref name="detail"/> is the reason read from the typed body, if any.</summary>
    public static BillingException FromApi(ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio answered {status}." : detail!;
        if (ex is ApiException<RawError> raw && string.IsNullOrWhiteSpace(detail))
        {
            var text = raw.Error.ReadAsString();
            if (!string.IsNullOrWhiteSpace(text) && text.Length < 500) reason = text;
        }

        return status switch
        {
            404 => new BillingException(404, "Not found at the billing system: " + reason, ex),
            401 or 403 => new BillingException(502, "The billing system is unavailable.", ex),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
            409 => new BillingException(409, reason, ex),
            422 => new BillingException(422, reason, ex),
            >= 400 and < 500 => new BillingException(status == 400 ? 400 : 422, reason, ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex),
        };
    }

    public static string? Join(System.Collections.Generic.IEnumerable<string>? errors) =>
        errors is null ? null : string.Join("; ", errors);

    public static bool IsStatus(ApiException ex, HttpStatusCode status) => ex.StatusCode == status;
}
