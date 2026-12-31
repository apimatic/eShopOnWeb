using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Subscription plan '{planHandle}' requires a payment method, which is not supported yet")
    {
    }
}
