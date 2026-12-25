using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ListSubscriptionComponentsForSiteFilter
{
    /// <summary>
    /// Allows fetching components allocation with matching currency based on provided values. Use in query <c>filter[currencies]=USD,EUR</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currencies")]
    [MinLength(1)]
    public IReadOnlyList<string>? Currencies { get; init; }

    /// <summary>
    /// Allows fetching components allocation with matching use_site_exchange_rate based on provided value. Use in query <c>filter[use_site_exchange_rate]=true</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    /// <summary>
    /// Nested filter used for List Subscription Components For Site Filter
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription")]
    public SubscriptionFilter? Subscription { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ListSubscriptionComponentsForSiteFilter? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Currencies.ValueEquals(other.Currencies)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && Subscription.ValueEquals(other.Subscription)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Currencies);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(Subscription);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
