using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException(string message) : base(message)
    {
    }
}
