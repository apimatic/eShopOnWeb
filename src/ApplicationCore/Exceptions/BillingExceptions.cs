using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base type for failures talking to the billing system of record.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>Billing settings are missing or point at something that does not exist.</summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>The billing system understood the request and refused it.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The billing system could not be reached or did not give a usable answer.
/// For a write, the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}
