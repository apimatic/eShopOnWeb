using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The caller asked for something this shop does not offer.</summary>
    InvalidRequest,
    /// <summary>The billing provider refused the request; the errors say why.</summary>
    Rejected,
    /// <summary>The billing provider is unreachable, misconfigured or answering nonsense.</summary>
    ProviderUnavailable,
    /// <summary>Worth trying again shortly.</summary>
    TemporarilyUnavailable,
    /// <summary>A write may or may not have taken effect. Must be settled, never reported as a failure.</summary>
    OutcomeUnknown
}

/// <summary>
/// The one failure type of the billing capability. <see cref="Exception.Message"/> is safe to show to a caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message,
        IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    /// <summary>The provider's own reasons for a <see cref="BillingFailure.Rejected"/> request.</summary>
    public IReadOnlyList<string> Errors { get; }
}
