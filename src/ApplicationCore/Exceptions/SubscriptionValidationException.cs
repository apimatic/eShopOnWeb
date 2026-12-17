using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionValidationException : Exception
{
    public SubscriptionValidationException(string message) : base(message)
    {
    }
}
