using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError { UnknownPlan, Rejected, Conflict, Unavailable, InvalidResponse }

public class BillingException(BillingError error = BillingError.InvalidResponse) : Exception
{
    public BillingError Error { get; } = error;
}
