using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public enum PayPalFailureKind
{
    /// <summary>PayPal answered and refused the request (4xx the caller can act on).</summary>
    Rejected,
    NotFound,
    /// <summary>Our own credentials / configuration were refused (not the caller's fault).</summary>
    Misconfigured,
    /// <summary>No usable answer: the write may or may not have happened.</summary>
    UnknownOutcome,
    /// <summary>PayPal answered with a server error.</summary>
    ProviderError
}

public class PayPalException : Exception
{
    public PayPalException(PayPalFailureKind kind, string message, HttpStatusCode? status = null, string? name = null, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Status = status;
        ErrorName = name;
        DebugId = debugId;
    }

    public PayPalFailureKind Kind { get; }
    public HttpStatusCode? Status { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }

    public bool IsAmbiguous => Kind == PayPalFailureKind.UnknownOutcome;
}

/// <summary>A business-rule refusal translated to an HTTP status for the caller.</summary>
public class PaymentApiException : Exception
{
    public PaymentApiException(int status, string message, string? code = null) : base(message)
    {
        Status = status;
        Code = code;
    }

    public int Status { get; }
    public string? Code { get; }
}
