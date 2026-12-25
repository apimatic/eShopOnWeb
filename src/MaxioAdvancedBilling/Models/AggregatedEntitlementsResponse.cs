using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record AggregatedEntitlementsResponse
{
    [JsonPropertyName("subscription_id")]
    public required int SubscriptionId { get; init; }

    [JsonPropertyName("customer_id")]
    public required int CustomerId { get; init; }

    /// <summary>
    /// The subscription's current state, e.g. <c>active</c>, <c>trialing</c>, <c>canceled</c>.
    /// </summary>
    [JsonPropertyName("status")]
    public required string Status
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("entitlements")]
    public required IReadOnlyList<AggregatedEntitlement> Entitlements
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(AggregatedEntitlementsResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return SubscriptionId.ValueEquals(other.SubscriptionId)
            && CustomerId.ValueEquals(other.CustomerId)
            && Status.ValueEquals(other.Status)
            && Entitlements.ValueEquals(other.Entitlements)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(SubscriptionId);
        hash.AddValue(CustomerId);
        hash.AddValue(Status);
        hash.AddValue(Entitlements);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
