using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The requested plan handle is not one of the configured product family's products.
/// Raised before any write reaches Maxio (cross-operation invariant: a subscription can
/// only be created for a handle the family listing returned).
/// </summary>
public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string message) : base(message)
    {
    }
}