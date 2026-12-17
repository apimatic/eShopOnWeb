using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionOperationInProgressException : Exception
{
    public SubscriptionOperationInProgressException(string message) : base(message)
    {
    }
}
