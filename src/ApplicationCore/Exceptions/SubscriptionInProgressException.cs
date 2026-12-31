using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionInProgressException : Exception
{
    public SubscriptionInProgressException()
        : base("A subscription request for this account is already being processed. Try again shortly.")
    {
    }
}
