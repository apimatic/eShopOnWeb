using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base class for failures reported by the billing provider.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The request was understood and refused. Repeating it unchanged will not help.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message) : base(message)
    {
        Errors = new[] { message };
    }

    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing service rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The provider could not be used (unreachable, throttled, failing or misconfigured). After a
/// write, the outcome is unknown.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
