using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum SubscriptionBillingError
{
    /// <summary>The caller sent something that cannot be processed as it stands.</summary>
    InvalidRequest,

    /// <summary>The authenticated user does not exist (any more).</summary>
    UnknownShopper,

    /// <summary>The request was understood, but refused.</summary>
    Rejected,

    /// <summary>The provider refused us, not the caller: credentials, catalog or integration fault.</summary>
    ProviderRefusedUs,

    /// <summary>The provider could not be reached or did not give a usable answer.</summary>
    ProviderUnavailable,

    /// <summary>The provider did not answer in time.</summary>
    ProviderTimeout,

    /// <summary>The request cannot be served right now, but the same request may succeed shortly.</summary>
    TryAgainLater
}

/// <summary>
/// The only exception subscription billing raises. <see cref="Exception.Message"/> is safe to show to the caller.
/// </summary>
public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(SubscriptionBillingError error,
        string message,
        bool outcomeUnknown = false,
        Exception? innerException = null) : base(message, innerException)
    {
        Error = error;
        OutcomeUnknown = outcomeUnknown;
    }

    public SubscriptionBillingError Error { get; }

    /// <summary>True when a write failed in a way that leaves open whether the provider carried it out.</summary>
    public bool OutcomeUnknown { get; }
}
