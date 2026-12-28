using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>An application-level failure with an HTTP status and a caller-safe message.</summary>
public class PaymentException : Exception
{
    public int HttpStatus { get; }
    public string Code { get; }
    public string? DebugId { get; init; }

    public PaymentException(int httpStatus, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
    }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException Invalid(string message) => new(400, "invalid_request", message);
}

/// <summary>A failure talking to PayPal, translated from the SDK's exception family at one place.</summary>
public class PayPalException : PaymentException
{
    public string Operation { get; }
    public int? ProviderStatus { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>True when PayPal may have acted (timeout / dropped connection / unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public PayPalException(string operation, int? providerStatus, string? name, string message, IEnumerable<string>? issues,
        string? debugId, bool outcomeUnknown, Exception? inner)
        : base(MapStatus(providerStatus, outcomeUnknown), name ?? (outcomeUnknown ? "paypal_outcome_unknown" : "paypal_error"),
              message, inner)
    {
        Operation = operation;
        ProviderStatus = providerStatus;
        Issues = (issues ?? Array.Empty<string>()).ToList();
        OutcomeUnknown = outcomeUnknown;
        DebugId = debugId;
    }

    public bool HasIssue(params string[] fragments) =>
        Issues.Any(i => fragments.Any(f => i.Contains(f, StringComparison.OrdinalIgnoreCase)));

    // Our own credentials/quota failing or an unknown outcome is not the caller's fault; a provider rejection is.
    private static int MapStatus(int? providerStatus, bool outcomeUnknown) =>
        outcomeUnknown ? 504
        : providerStatus is 401 or 403 or 429 or null or >= 500 ? 502
        : providerStatus == 404 ? 404
        : 422;
}
