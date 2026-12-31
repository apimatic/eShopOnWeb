namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingNotConfiguredException : BillingException
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}
