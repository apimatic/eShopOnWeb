using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure that maps to a caller-facing HTTP status. Messages never carry card data.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public PaymentException(int statusCode, string message, string? debugId = null,
        IReadOnlyList<string>? issues = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }
}

/// <summary>PayPal answered and refused (4xx). <see cref="ProviderStatus"/> is PayPal's own status.</summary>
public class ProviderRefusedException : PaymentException
{
    public int ProviderStatus { get; }

    public ProviderRefusedException(int providerStatus, string message, string? debugId, IReadOnlyList<string> issues, Exception? inner = null)
        : base(MapStatus(providerStatus), message, debugId, issues, inner)
    {
        ProviderStatus = providerStatus;
    }

    // 401/403 = our credentials, not the caller's fault; 5xx = provider trouble.
    private static int MapStatus(int s) => s switch
    {
        401 or 403 => 502,
        404 => 502,
        409 => 409,
        400 or 422 => 422,
        >= 500 => 502,
        _ => 502
    };

    public bool HasIssue(string issue) => System.Linq.Enumerable.Contains(Issues, issue);
}

/// <summary>No usable answer: the write may or may not have landed. Settled by replaying the same key.</summary>
public class ProviderUnavailableException : PaymentException
{
    public ProviderUnavailableException(string message, Exception? inner = null)
        : base(504, message, null, null, inner) { }
}
