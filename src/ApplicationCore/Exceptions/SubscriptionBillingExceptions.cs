using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised when the requested plan is not part of the configured billing catalog.
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"The subscription plan '{planHandle}' is not available in the configured product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>
/// Raised when required billing configuration is missing or unusable.
/// </summary>
public class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message) : base(message)
    {
    }

    public BillingConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when the billing provider cannot be reached or times out.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message) : base(message)
    {
    }

    public BillingUnavailableException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
