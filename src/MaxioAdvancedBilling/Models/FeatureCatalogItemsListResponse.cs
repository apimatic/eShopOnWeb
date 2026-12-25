using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record FeatureCatalogItemsListResponse
{
    [JsonPropertyName("features")]
    public required IReadOnlyList<FeatureCatalogItem> Features
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The number of subscriptions on this product/component that would be affected if a feature catalog item change were propagated with <c>propagate_to_subscriptions=true</c>.
    /// </summary>
    [JsonPropertyName("subscriptions_count")]
    public required int SubscriptionsCount { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(FeatureCatalogItemsListResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Features.ValueEquals(other.Features)
            && SubscriptionsCount.ValueEquals(other.SubscriptionsCount)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Features);
        hash.AddValue(SubscriptionsCount);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
