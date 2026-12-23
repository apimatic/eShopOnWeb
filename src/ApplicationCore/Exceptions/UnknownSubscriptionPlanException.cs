using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class UnknownSubscriptionPlanException : Exception
{
    public UnknownSubscriptionPlanException()
        : base("The requested plan is not available. Choose a planHandle returned by the subscription plans endpoint.")
    {
    }
}
