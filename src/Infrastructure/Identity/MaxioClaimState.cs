namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Lifecycle state of a Maxio claim row (see <see cref="MaxioCustomerLink"/> and <see cref="MaxioSubscriptionClaim"/>).
/// Pending means a Maxio write may be in flight or crashed mid-flight; Done means the provider-side
/// write is confirmed and its provider id recorded; Failed means the provider definitively refused.
/// </summary>
public enum MaxioClaimState
{
    Pending,
    Done,
    Failed
}