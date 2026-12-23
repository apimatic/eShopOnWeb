using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The requested plan is not one of the plans this shop offers.</summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string productHandle)
        : base($"'{productHandle}' is not an available subscription plan.")
    {
        ProductHandle = productHandle;
    }

    public string ProductHandle { get; }
}

/// <summary>The plan exists but needs something this API does not collect (a payment method).</summary>
public class SubscriptionPlanNotSupportedException : Exception
{
    public SubscriptionPlanNotSupportedException(string productHandle)
        : base($"The plan '{productHandle}' requires a payment method, which this API does not collect.")
    {
        ProductHandle = productHandle;
    }

    public string ProductHandle { get; }
}
