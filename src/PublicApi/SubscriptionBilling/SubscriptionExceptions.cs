using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>The requested plan is not available in the configured Maxio product family.</summary>
internal sealed class SubscriptionValidationException : Exception
{
    public SubscriptionValidationException(string message) : base(message) { }
}

/// <summary>The authenticated token could not be mapped to an eShopOnWeb user.</summary>
internal sealed class SubscriptionAuthorizationException : Exception
{
    public SubscriptionAuthorizationException(string message) : base(message) { }
}
