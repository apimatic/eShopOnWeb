using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record Movement
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("timestamp")]
    public DateTimeOffset? Timestamp { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("amount_in_cents")]
    public long? AmountInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("amount_formatted")]
    public string? AmountFormatted { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("breakouts")]
    public Breakouts? Breakouts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_items")]
    public IReadOnlyList<MovementLineItem>? LineItems { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_id")]
    public int? SubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscriber_name")]
    public string? SubscriberName { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(Movement? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Timestamp.ValueEquals(other.Timestamp)
            && AmountInCents.ValueEquals(other.AmountInCents)
            && AmountFormatted.ValueEquals(other.AmountFormatted)
            && Description.ValueEquals(other.Description)
            && Category.ValueEquals(other.Category)
            && Breakouts.ValueEquals(other.Breakouts)
            && LineItems.ValueEquals(other.LineItems)
            && SubscriptionId.ValueEquals(other.SubscriptionId)
            && SubscriberName.ValueEquals(other.SubscriberName)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Timestamp);
        hash.AddValue(AmountInCents);
        hash.AddValue(AmountFormatted);
        hash.AddValue(Description);
        hash.AddValue(Category);
        hash.AddValue(Breakouts);
        hash.AddValue(LineItems);
        hash.AddValue(SubscriptionId);
        hash.AddValue(SubscriberName);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
