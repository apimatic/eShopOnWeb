using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>How a Maxio call failed, which decides both reconciliation and the caller-facing status.</summary>
internal enum MaxioFailureKind
{
    /// <summary>Maxio answered with a 4xx (other than 404): it refused the request.</summary>
    Rejected,

    /// <summary>Maxio answered 404.</summary>
    NotFound,

    /// <summary>Maxio answered 5xx, or answered something this integration cannot accept.</summary>
    ProviderFailure,

    /// <summary>No usable answer: connection failure, timeout, budget exhausted, or an unreadable 2xx body. A write may have landed.</summary>
    Unknown,

    /// <summary>Our own credentials are missing or could not be applied.</summary>
    Misconfigured,
}

/// <summary>Internal failure type for one Maxio call; converted to <see cref="SubscriptionBillingException"/> at the service boundary.</summary>
internal sealed class MaxioCallException : Exception
{
    public MaxioCallException(string operation, MaxioFailureKind kind, HttpStatusCode? statusCode, string? providerMessage, string logDetail, Exception? innerException)
        : base($"Maxio {operation} failed ({kind}{(statusCode is null ? "" : $", HTTP {(int)statusCode}")}).", innerException)
    {
        Operation = operation;
        Kind = kind;
        StatusCode = statusCode;
        ProviderMessage = providerMessage;
        LogDetail = logDetail;
    }

    public string Operation { get; }
    public MaxioFailureKind Kind { get; }
    public HttpStatusCode? StatusCode { get; }

    /// <summary>Maxio's own human-readable validation text (from a typed error body); safe to show the shopper.</summary>
    public string? ProviderMessage { get; }

    /// <summary>Diagnostic text for logs only (clipped raw body etc.); never sent to the caller.</summary>
    public string LogDetail { get; }

    public static MaxioCallException FromStatus(string operation, HttpStatusCode status, string? providerMessage, string logDetail, Exception? inner)
    {
        var code = (int)status;
        var kind = code == 404 ? MaxioFailureKind.NotFound
            : code >= 500 ? MaxioFailureKind.ProviderFailure
            : code >= 400 ? MaxioFailureKind.Rejected
            : MaxioFailureKind.ProviderFailure;
        return new MaxioCallException(operation, kind, status, providerMessage, logDetail, inner);
    }

    public static MaxioCallException Unknown(string operation, string logDetail, Exception? inner = null) =>
        new(operation, MaxioFailureKind.Unknown, null, null, logDetail, inner);

    public static MaxioCallException Unacceptable(string operation, string logDetail) =>
        new(operation, MaxioFailureKind.ProviderFailure, null, null, logDetail, null);
}
