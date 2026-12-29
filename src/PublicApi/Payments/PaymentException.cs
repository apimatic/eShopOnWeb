using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }

    public static PaymentException NotFound(string what) => new(404, $"{what} was not found.", "not_found");
    public static PaymentException Conflict(string message, string? code = null) => new(409, message, code ?? "conflict");
    public static PaymentException Invalid(string message) => new(400, message, "invalid_request");
}

/// <summary>A failure talking to PayPal. Carries what PayPal said (error name and issues) for the service layer to act on.</summary>
public sealed class PayPalException : PaymentException
{
    public PayPalException(int statusCode, string message, int? providerStatus, string? providerError,
        IReadOnlyList<string> issues, bool outcomeUnknown, Exception? inner = null)
        : base(statusCode, message, providerError ?? "paypal_error", inner)
    {
        ProviderStatus = providerStatus;
        Issues = issues;
        OutcomeUnknown = outcomeUnknown;
    }

    public int? ProviderStatus { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>The write may or may not have taken effect at PayPal (timeout / dropped connection / unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }
}
