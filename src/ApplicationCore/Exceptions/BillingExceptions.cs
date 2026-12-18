using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}

public class BillingIntegrationException : Exception
{
    public int UpstreamStatusCode { get; }

    public BillingIntegrationException(string message, int upstreamStatusCode = 0, Exception? innerException = null)
        : base(message, innerException)
    {
        UpstreamStatusCode = upstreamStatusCode;
    }
}

public class PlanNotFoundException : Exception
{
    public string PlanHandle { get; }

    public PlanNotFoundException(string planHandle)
        : base($"Subscription plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }
}

public class PlanRequiresPaymentMethodException : Exception
{
    public string PlanHandle { get; }

    public PlanRequiresPaymentMethodException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method, which this endpoint does not collect.")
    {
        PlanHandle = planHandle;
    }
}
