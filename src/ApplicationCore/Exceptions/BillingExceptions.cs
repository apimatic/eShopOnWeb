using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for subscription billing failures. Messages are safe to show to API callers.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>Billing settings are missing or unusable on this server.</summary>
public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// The billing system could not be reached or is temporarily failing. A write that ends
/// this way may or may not have been applied.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing system answered in a way this integration cannot act on (bad credentials, unexpected response).</summary>
public class BillingProviderException : BillingException
{
    public BillingProviderException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The request was understood and refused, e.g. a validation error.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyList<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.")
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

public class PlanNotFoundException : BillingException
{
    public PlanNotFoundException(string planHandle) : base($"No subscription plan with handle '{planHandle}' is available.")
    {
    }
}
