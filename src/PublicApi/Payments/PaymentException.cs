using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A payment failure translated for the API boundary: carries the HTTP status to answer with,
/// a stable code, a caller-safe message and the provider's correlation id.
/// </summary>
public sealed class PaymentException : Exception
{
    public PaymentException(int httpStatus, string code, string message, string? debugId = null,
        IReadOnlyList<string>? issues = null, bool outcomeUnknown = false, bool providerRefusal = false, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        Code = code;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
        ProviderRefusal = providerRefusal;
    }

    public int HttpStatus { get; }

    /// <summary>The HTTP status PayPal itself answered with (0 when it never answered).</summary>
    public int ProviderStatus { get; init; }
    public string Code { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    /// <summary>The write may or may not have reached the provider (transport failure, timeout, 5xx).</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>The provider answered with a 4xx: the request itself was refused.</summary>
    public bool ProviderRefusal { get; }

    public static PaymentException NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentException Conflict(string code, string message) => new(409, code, message);
    public static PaymentException BadRequest(string message) => new(400, "invalid_request", message);
}
