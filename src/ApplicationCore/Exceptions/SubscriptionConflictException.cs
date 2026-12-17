using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}
