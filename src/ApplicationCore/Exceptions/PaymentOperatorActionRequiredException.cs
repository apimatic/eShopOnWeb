using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperatorActionRequiredException : Exception
{
    public PaymentOperatorActionRequiredException(string message) : base(message)
    {
    }

    public PaymentOperatorActionRequiredException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
