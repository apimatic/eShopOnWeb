using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing provider understood the request and refused it.</summary>
    Rejected,

    /// <summary>The billing provider could not be reached or is temporarily failing.</summary>
    Unavailable,

    /// <summary>This application's billing settings are missing or wrong.</summary>
    Misconfigured,

    /// <summary>The billing provider answered in a way this application does not understand.</summary>
    UnexpectedResponse
}

/// <summary>
/// A billing operation failed. The message is safe to show to API callers.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailure failure, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingFailure Failure { get; }

    public IReadOnlyList<string> Errors { get; }
}
