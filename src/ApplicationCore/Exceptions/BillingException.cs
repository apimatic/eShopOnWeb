using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingErrorKind
{
    /// <summary>The provider refused the request as invalid. Nothing was changed.</summary>
    Rejected,

    /// <summary>The provider could not be reached or is throttling. Safe to retry.</summary>
    Unavailable,

    /// <summary>The provider or our configuration of it failed. Nothing was changed.</summary>
    ProviderFailure,

    /// <summary>A write was sent and no usable answer came back: it may or may not have happened.</summary>
    OutcomeUnknown
}

/// <summary>A billing provider failure. The message is safe to show to API callers.</summary>
public class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string message, Exception? innerException = null,
        IReadOnlyList<string>? errors = null) : base(message, innerException)
    {
        Kind = kind;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>Validation messages the provider returned for a rejected request.</summary>
    public IReadOnlyList<string> Errors { get; }
}
