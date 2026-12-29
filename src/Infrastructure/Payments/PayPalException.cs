using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public enum PayPalFailureKind
{
    /// <summary>PayPal answered 4xx: the request was refused. Definitive; never resent.</summary>
    Rejected,
    /// <summary>PayPal answered 5xx. Definitive for the call; never resent by the SDK.</summary>
    ProviderFault,
    /// <summary>No usable answer (timeout, dropped connection, unreadable 2xx): the write may or may not have happened.</summary>
    Unknown,
    /// <summary>Our own credentials / access were refused or missing (401/403, auth scheme failure).</summary>
    Credentials
}

public class PayPalException : Exception
{
    public PayPalFailureKind Kind { get; }
    public int? HttpStatus { get; }
    public string? Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public PayPalException(PayPalFailureKind kind, string message, int? httpStatus = null, string? name = null,
        string? debugId = null, IReadOnlyList<string>? issues = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        HttpStatus = httpStatus;
        Name = name;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public bool HasIssue(params string[] fragments)
    {
        foreach (var issue in Issues)
            foreach (var f in fragments)
                if (issue.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>Business-level failure of a payment operation, carrying the HTTP status the API should answer with.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public string? DebugId { get; }

    public PaymentException(int statusCode, string code, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }
}
