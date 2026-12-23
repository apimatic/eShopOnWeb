using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The single failure type for calls to the billing provider. <see cref="Exception.Message"/> and
/// <see cref="Details"/> are caller-safe: they never carry provider SDK type names, URLs or credentials.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(
        BillingFailureKind kind,
        string message,
        int? providerStatusCode = null,
        IReadOnlyList<string>? details = null,
        bool outcomeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        Details = details ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status the provider answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }

    /// <summary>The provider's own validation messages for a <see cref="BillingFailureKind.Rejected"/> request.</summary>
    public IReadOnlyList<string> Details { get; }

    /// <summary>
    /// True when this failure happened on a WRITE that may nevertheless have been applied by the provider.
    /// Such a failure must be settled by re-reading the provider, never reported as "it failed".
    /// </summary>
    public bool OutcomeUnknown { get; }
}
