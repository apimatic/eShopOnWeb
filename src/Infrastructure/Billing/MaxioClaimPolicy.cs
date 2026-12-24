using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal static class MaxioClaimPolicy
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    public static bool IsStale(DateTimeOffset claimedUtc, DateTimeOffset nowUtc)
    {
        return claimedUtc + LeaseDuration <= nowUtc;
    }
}