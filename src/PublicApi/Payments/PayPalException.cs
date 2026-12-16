using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PayPalException : Exception
{
    public PayPalException(string message, int statusCode, bool outcomeUnknown = false,
        string? providerName = null, string? providerDebugId = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
        ProviderName = providerName;
        ProviderDebugId = providerDebugId;
    }

    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
    public string? ProviderName { get; }
    public string? ProviderDebugId { get; }

    public static PayPalException FromProvider(string operation, HttpStatusCode status, string? name, string? message, string? debugId)
    {
        var providerStatus = (int)status;
        var mappedStatus = providerStatus is 401 or 403 ? 502
            : providerStatus == 429 ? 503
            : providerStatus is >= 400 and < 500 ? providerStatus
            : 502;
        var safeMessage = string.IsNullOrWhiteSpace(message) ? "PayPal rejected the request." : message;
        var full = $"PayPal {operation} failed (HTTP {providerStatus}{(string.IsNullOrWhiteSpace(name) ? string.Empty : ", " + name)}): {safeMessage}";
        return new PayPalException(full, mappedStatus, false, name, debugId);
    }
}
