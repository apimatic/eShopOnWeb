using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentNotFoundException : Exception
{
    public PaymentNotFoundException(string message) : base(message)
    {
    }
}
