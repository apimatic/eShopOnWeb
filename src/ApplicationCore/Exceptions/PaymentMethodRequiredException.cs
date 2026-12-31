using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"Plan '{planHandle}' requires a payment method, which eShopOnWeb does not collect yet")
    {
    }
}
