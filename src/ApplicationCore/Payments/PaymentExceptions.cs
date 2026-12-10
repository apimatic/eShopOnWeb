using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public enum PaymentGatewayErrorKind
{
    /// <summary>PayPal rejected the request (validation, decline, business rule). The caller can act on it.</summary>
    Rejected,
    /// <summary>The PayPal object does not exist.</summary>
    NotFound,
    /// <summary>Our PayPal credentials were refused — an operator problem, not the caller's.</summary>
    ProviderAuthentication,
    /// <summary>PayPal throttled us.</summary>
    RateLimited,
    /// <summary>PayPal unreachable, timed out, or failed; nothing was changed.</summary>
    ProviderUnavailable,
    /// <summary>PayPal answered with something we could not read.</summary>
    InvalidResponse,
    /// <summary>A write may or may not have happened at PayPal; repeating the same request settles it.</summary>
    OutcomeUnknown
}

/// <summary>A payment-processor failure, carrying only caller-safe details.</summary>
public class PaymentGatewayException : Exception
{
    public PaymentGatewayException(PaymentGatewayErrorKind kind, string message, int? providerStatusCode = null,
        string? providerErrorName = null, string? debugId = null, IReadOnlyList<string>? issues = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        ProviderErrorName = providerErrorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public PaymentGatewayErrorKind Kind { get; }
    public int? ProviderStatusCode { get; }
    public string? ProviderErrorName { get; }
    /// <summary>PayPal's correlation id for the failed call.</summary>
    public string? DebugId { get; }
    /// <summary>PayPal's issue codes (error details), when it sent any.</summary>
    public IReadOnlyList<string> Issues { get; }
}

/// <summary>A write whose outcome could not be settled before returning.</summary>
public sealed class PaymentOutcomeUnknownException : PaymentGatewayException
{
    public PaymentOutcomeUnknownException(string message, string? knownPayPalOrderId = null, Exception? inner = null)
        : base(PaymentGatewayErrorKind.OutcomeUnknown, message, inner: inner)
    {
        KnownPayPalOrderId = knownPayPalOrderId;
    }

    /// <summary>The PayPal order id, when the order was created before the outcome became unknown.</summary>
    public string? KnownPayPalOrderId { get; }
}

public sealed class PaymentValidationException : Exception
{
    public PaymentValidationException(string message) : base(message) { }
}

public sealed class PaymentNotFoundException : Exception
{
    public PaymentNotFoundException(string message) : base(message) { }
}

/// <summary>The operation is not allowed in the current state, or the same operation is already running.</summary>
public sealed class PaymentConflictException : Exception
{
    public PaymentConflictException(string message) : base(message) { }
}

/// <summary>
/// The order's authorization can no longer be captured or renewed. The message tells the operator what to do.
/// </summary>
public sealed class AuthorizationNotRenewableException : Exception
{
    public AuthorizationNotRenewableException(string message, string? debugId) : base(message)
    {
        DebugId = debugId;
    }

    public string? DebugId { get; }
}
