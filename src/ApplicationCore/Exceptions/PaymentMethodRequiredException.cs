namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentMethodRequiredException : BillingException
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which cannot be collected here.")
    {
    }
}
