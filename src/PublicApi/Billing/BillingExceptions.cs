using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An outcome the app reports to the caller as a 4xx/5xx with a safe reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when the connection failed after the write may already have reached Maxio.</summary>
    public bool OutcomeUnknown { get; }
    /// <summary>True when Maxio itself refused the request (a 4xx answer), so nothing was changed.</summary>
    public bool Refused { get; }

    public BillingException(int status, string reason, bool outcomeUnknown = false, bool refused = false) : base(reason)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
        Refused = refused;
    }
}

internal static class MaxioErrors
{
    /// <summary>Single place that turns any SDK failure into a BillingException with a safe reason.</summary>
    public static BillingException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case ResponseDeserializationException:
                return new BillingException(502, "The billing system returned an unreadable answer.", write);
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.", write);
            case SdkConnectionException:
                return new BillingException(504, "The billing system could not be reached.", write);
            case AuthSchemeException:
                return new BillingException(502, "The billing system rejected the app's credentials.");
            case ApiException api:
                var code = (int)api.StatusCode;
                if (code is 401 or 403) return new BillingException(502, "The billing system rejected the app's credentials.");
                if (code == 429 || code >= 500) return new BillingException(503, "The billing system is unavailable, try again later.");
                if (code == 404) return new BillingException(502, "The billing system does not know the requested record.", refused: true);
                return new BillingException(code is 400 or 409 or 422 ? code : 422,
                    "Maxio refused the request: " + Reason(api), refused: true);
            case OperationCanceledException:
                return new BillingException(504, "The billing call was cancelled or timed out.", write);
            default:
                return new BillingException(502, "The billing call failed unexpectedly.", write);
        }
    }

    public static bool IsStatus(Exception ex, int status) => ex is ApiException a && (int)a.StatusCode == status;

    private static string Reason(ApiException api)
    {
        try
        {
            var err = api.GetType().GetProperty("Error")?.GetValue(api);
            if (err is RawError raw) return Trim(raw.ReadAsString());
            if (err is ApiError)
            {
                foreach (var m in err.GetType().GetMethods().Where(m => m.Name.StartsWith("TryGet") && m.GetParameters().Length == 1))
                {
                    var args = new object?[] { null };
                    if (m.Invoke(err, args) is true && args[0] is { } v)
                    {
                        if (v is ErrorListResponse1 l) return Trim(string.Join("; ", l.Errors));
                        if (v is RawError r) return Trim(r.ReadAsString());
                        return Trim(v.ToString() ?? "");
                    }
                }
            }
        }
        catch (Exception) { /* fall through to the generic text */ }
        return $"HTTP {(int)api.StatusCode}";
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;
}
