using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public enum MaxioError
{
    Configuration,
    PlanUnavailable,
    Conflict,
    Rejected,
    RateLimited,
    Timeout,
    InvalidResponse
}

public sealed class MaxioException(MaxioError error) : Exception("Billing request failed.")
{
    public MaxioError Error { get; } = error;
}
