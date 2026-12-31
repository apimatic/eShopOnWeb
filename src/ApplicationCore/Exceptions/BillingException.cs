using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system answered in a way the application cannot act on.
/// </summary>
public class BillingException : Exception
{
    public BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// Billing settings are missing or point at something that does not exist.
/// </summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or is temporarily failing. For writes,
/// the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing system refused the request. The messages are safe to show to the shopper.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing service rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}
