namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionPlanNotFoundException : BillingException
{
    public SubscriptionPlanNotFoundException(string planHandle) : base($"No subscription plan with handle '{planHandle}' exists.")
    {
    }
}
