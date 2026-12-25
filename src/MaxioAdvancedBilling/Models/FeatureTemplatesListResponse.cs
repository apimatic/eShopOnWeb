using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record FeatureTemplatesListResponse
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<FeatureTemplate> Items
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Total number of feature templates matching the filters, across all pages.
    /// </summary>
    [JsonPropertyName("total_count")]
    public required int TotalCount { get; init; }

    /// <summary>
    /// Number of archived feature templates matching the filters. Returned as <c>0</c> unless the active result set is empty or <c>status=archived</c> was requested.
    /// </summary>
    [JsonPropertyName("archived_count")]
    public required int ArchivedCount { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(FeatureTemplatesListResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Items.ValueEquals(other.Items)
            && TotalCount.ValueEquals(other.TotalCount)
            && ArchivedCount.ValueEquals(other.ArchivedCount)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Items);
        hash.AddValue(TotalCount);
        hash.AddValue(ArchivedCount);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
