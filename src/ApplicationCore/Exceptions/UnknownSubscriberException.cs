namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class UnknownSubscriberException : BillingException
{
    public UnknownSubscriberException() : base("The signed-in user no longer exists.")
    {
    }
}
