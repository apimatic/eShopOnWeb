using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum PaymentErrorKind
{
    BadRequest,
    NotFound,
    Conflict,
    Unprocessable,
    PaymentDeclined,
    PayerActionRequired,
    AuthorizationExpired,
    UpstreamFailure,
    OutcomeUnknown
}

/// <summary>A caller-safe payment failure. The message never carries card data or SDK internals.</summary>
public class PaymentException : Exception
{
    public PaymentErrorKind Kind { get; }
    public string? DebugId { get; }

    public PaymentException(PaymentErrorKind kind, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        DebugId = debugId;
    }
}
