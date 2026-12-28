using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A failure the API reports to its caller with a deliberate HTTP status and a caller-safe message.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }

    /// <summary>PayPal's own HTTP status when the failure came from PayPal.</summary>
    public int? ProviderStatus { get; init; }
    public string? DebugId { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();

    /// <summary>True when PayPal may have carried the operation out although we got no usable answer.</summary>
    public bool OutcomeUnknown { get; init; }

    public bool HasIssue(string fragment)
    {
        foreach (var i in Issues)
        {
            if (i.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return Code.Contains(fragment, StringComparison.OrdinalIgnoreCase);
    }

    public static PaymentException BadRequest(string message) => new(400, "invalid_request", message);
    public static PaymentException NotFound(string message) => new(404, "not_found", message);
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
}
