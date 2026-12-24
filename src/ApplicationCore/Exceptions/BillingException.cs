using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailureKind
{
    Validation,
    PlanNotFound,
    InProgress,
    ProviderUnavailable,
    Timeout,
    MalformedResponse
}

/// <summary>
/// A caller-safe billing failure. Messages never contain provider payloads,
/// credentials, or SDK exception text.
/// </summary>
public class BillingException : Exception
{
    public BillingException(
        BillingFailureKind kind,
        string message,
        int? providerStatusCode = null,
        IReadOnlyList<string>? providerErrors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }
    public int? ProviderStatusCode { get; }
    public IReadOnlyList<string> ProviderErrors { get; }
}