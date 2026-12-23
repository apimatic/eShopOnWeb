using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum BillingError { UnknownPlan, Rejected, Conflict, Unavailable, Timeout, InvalidResponse }

public sealed class BillingException(BillingError error) : Exception("Subscription billing request failed.")
{
    public BillingError Error { get; } = error;
}
