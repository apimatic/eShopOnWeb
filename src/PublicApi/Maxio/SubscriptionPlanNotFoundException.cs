using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The requested plan handle is not among the plans in the configured family.</summary>
public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message) { }
}
