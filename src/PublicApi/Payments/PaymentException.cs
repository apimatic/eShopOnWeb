using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public enum FailureKind
{
    /// <summary>Our own validation / state rule.</summary>
    Request,
    /// <summary>PayPal answered and refused the request.</summary>
    Rejected,
    /// <summary>No usable answer (connection, timeout, unreadable 2xx, 5xx): the write may or may not have landed.</summary>
    Unknown,
    /// <summary>Our credentials / quota with PayPal.</summary>
    Provider
}

public sealed class PaymentException : Exception
{
    public PaymentException(int statusCode, string message, FailureKind kind = FailureKind.Request, string? code = null,
        string? debugId = null, int? providerStatus = null, IReadOnlyList<string>? issues = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Kind = kind;
        Code = code;
        DebugId = debugId;
        ProviderStatus = providerStatus;
        Issues = issues ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public FailureKind Kind { get; }
    public string? Code { get; }
    public string? DebugId { get; }
    public int? ProviderStatus { get; }
    public IReadOnlyList<string> Issues { get; }

    /// <summary>True when a find against PayPal's own record should be attempted before giving up on a write.</summary>
    public bool WarrantsFind => Kind is FailureKind.Rejected or FailureKind.Unknown;

    public static PaymentException NotFound(string what) => new(404, $"{what} was not found.", code: "NOT_FOUND");
    public static PaymentException Invalid(string message) => new(400, message, code: "INVALID_REQUEST");
    public static PaymentException Conflict(string message, string code = "INVALID_STATE") => new(409, message, code: code);
}
