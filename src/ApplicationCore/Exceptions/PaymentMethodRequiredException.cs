using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string planHandle)
        : base($"The plan '{planHandle}' requires a payment method on file, which is not supported here yet")
    {
    }
}
