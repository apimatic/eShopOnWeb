using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public enum BillingFailureKind
{
    Provider,
    Validation,
    Unavailable,
    Transport,
    Timeout,
    ResponseUnreadable,
    UnknownOutcome
}

/// <summary>
/// A sanitized billing-provider failure. Messages are safe to return to an API caller.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(
        BillingFailureKind failureKind,
        string callerSafeMessage,
        int? providerStatusCode = null,
        Exception? innerException = null)
        : base(callerSafeMessage, innerException)
    {
        FailureKind = failureKind;
        ProviderStatusCode = providerStatusCode;
    }

    public BillingFailureKind FailureKind { get; }

    public int? ProviderStatusCode { get; }
}

public class BillingTransportException : BillingProviderException
{
    public BillingTransportException(string callerSafeMessage, Exception innerException)
        : base(BillingFailureKind.Transport, callerSafeMessage, null, innerException)
    {
    }
}

public sealed class BillingTimeoutException : BillingTransportException
{
    public BillingTimeoutException(string callerSafeMessage, Exception innerException)
        : base(callerSafeMessage, innerException)
    {
    }
}

public sealed class BillingUnknownOutcomeException : BillingProviderException
{
    public BillingUnknownOutcomeException(string callerSafeMessage, int? providerStatusCode, Exception? innerException = null)
        : base(BillingFailureKind.UnknownOutcome, callerSafeMessage, providerStatusCode, innerException)
    {
    }
}

public sealed class InvalidSubscriptionPlanException : Exception
{
    public InvalidSubscriptionPlanException(string message)
        : base(message)
    {
    }
}

public sealed class SubscriptionPlanCatalogUnavailableException : Exception
{
    public SubscriptionPlanCatalogUnavailableException(string message)
        : base(message)
    {
    }
}

public sealed class SubscriptionClaimInProgressException : Exception
{
    public SubscriptionClaimInProgressException(string message)
        : base(message)
    {
    }
}