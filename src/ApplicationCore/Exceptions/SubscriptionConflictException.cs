using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}
