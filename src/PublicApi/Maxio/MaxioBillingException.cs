using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(HttpStatusCode statusCode)
        : base("The billing service could not complete the request.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class SubscriptionEnrollmentConflictException : Exception
{
    public SubscriptionEnrollmentConflictException()
        : base("A subscription enrollment for this plan is already in progress.")
    {
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException()
        : base("The requested subscription plan is not available.")
    {
    }
}

public sealed class SubscriptionPaymentMethodRequiredException : Exception
{
    public SubscriptionPaymentMethodRequiredException()
        : base("This plan requires a payment method, which this signup flow does not collect.")
    {
    }
}
