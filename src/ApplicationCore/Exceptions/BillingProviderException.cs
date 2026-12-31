using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The provider could not be reached, timed out or answered with something unusable.</summary>
    Unavailable,

    /// <summary>The provider refused our credentials or does not know our catalog.</summary>
    Misconfigured,

    /// <summary>The provider is throttling this application.</summary>
    Throttled,

    /// <summary>The provider refused the request itself.</summary>
    Rejected
}

/// <summary>
/// A billing provider call failed. The message is safe to show to the caller; the cause is in
/// <see cref="Exception.InnerException"/>.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
