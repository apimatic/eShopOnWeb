namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PlanNotFoundException : BillingException
{
    public PlanNotFoundException(string planHandle) : base($"No subscription plan found with handle '{planHandle}'.")
    {
    }
}
