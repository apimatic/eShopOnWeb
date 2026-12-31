using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

// Messages on these exceptions are returned to API callers, so they must never carry
// credentials, URLs or internal type names.

/// <summary>A failure reported by, or while talking to, the billing system.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}

/// <summary>The billing system refused the request; nothing was changed.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing system could not be reached or could not answer; nothing was changed.</summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>This application is set up wrongly for the billing system (credentials, site or catalog).</summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>A write was sent but its result is not known.</summary>
public class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class UnknownPlanException : Exception
{
    public UnknownPlanException(string message) : base(message)
    {
    }
}

/// <summary>Another enrollment for this shopper is running or has not been confirmed yet.</summary>
public class SubscriptionPendingException : Exception
{
    public SubscriptionPendingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
