using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public enum BillingFailure { Configuration, Rejected, Unavailable, Timeout, InvalidResponse }

public sealed class MaxioException(BillingFailure failure) : Exception("Subscription billing failed.")
{
    public BillingFailure Failure { get; } = failure;
}
