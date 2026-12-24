using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum MaxioFailure { Configuration, NotFound, InvalidResponse, Conflict, Rejected, Unavailable, Timeout, RateLimited }

// Never propagate provider error bodies, request URLs or customer data to the caller.
public sealed class MaxioException(MaxioFailure failure) : Exception("Billing request failed.")
{
    public MaxioFailure Failure { get; } = failure;
}
