using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class MaxioOutcomeUnknownException : MaxioBillingException
{
    public MaxioOutcomeUnknownException(string message, Exception? innerException = null)
        : base(message, innerException: innerException)
    {
    }
}
