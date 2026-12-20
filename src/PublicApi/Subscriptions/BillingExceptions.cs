using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>The request cannot be satisfied (for example, an unknown plan handle). Maps to 400.</summary>
public sealed class BillingRequestException(string message) : Exception(message);

/// <summary>Another request already owns the claim for this write. Maps to 409.</summary>
public sealed class BillingConflictException(string message) : Exception(message);

/// <summary>
/// A Maxio request failed. <see cref="ProviderStatus"/> preserves the provider's status so the
/// API boundary can distinguish caller mistakes from provider failures; <see cref="Message"/>
/// is always safe to show to the caller.
/// </summary>
public sealed class BillingProviderException(string message, int? providerStatus = null) : Exception(message)
{
    public int? ProviderStatus { get; } = providerStatus;
}
