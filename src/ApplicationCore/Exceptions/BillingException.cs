using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures reported by, or while talking to, the billing system.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing system understood the request and refused it. The message is fit to show to the caller.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or failed. The outcome of a write is unknown; retrying is safe.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// eShopOnWeb's billing settings are missing or were not accepted. Needs an operator; retrying will not help.
/// </summary>
public class BillingConfigurationException : BillingException
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}
