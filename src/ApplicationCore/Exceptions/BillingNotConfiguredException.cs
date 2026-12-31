namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException() : base("Subscription billing is not configured.")
    {
    }
}
