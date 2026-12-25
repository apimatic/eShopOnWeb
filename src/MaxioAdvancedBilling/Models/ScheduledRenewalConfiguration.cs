using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ScheduledRenewalConfiguration
{
    /// <summary>
    /// ID of the renewal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    /// <summary>
    /// ID of the site to which the renewal belongs.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("site_id")]
    public int? SiteId { get; init; }

    /// <summary>
    /// The id of the subscription.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_id")]
    public int? SubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("starts_at")]
    public DateTimeOffset? StartsAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("ends_at")]
    public DateTimeOffset? EndsAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("lock_in_at")]
    public DateTimeOffset? LockInAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("scheduled_renewal_configuration_items")]
    public IReadOnlyList<ScheduledRenewalConfigurationItem>? ScheduledRenewalConfigurationItems { get; init; }

    /// <summary>
    /// Contract linked to the scheduled renewal configuration.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("contract")]
    public Contract? Contract { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ScheduledRenewalConfiguration? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && SiteId.ValueEquals(other.SiteId)
            && SubscriptionId.ValueEquals(other.SubscriptionId)
            && StartsAt.ValueEquals(other.StartsAt)
            && EndsAt.ValueEquals(other.EndsAt)
            && LockInAt.ValueEquals(other.LockInAt)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && Status.ValueEquals(other.Status)
            && ScheduledRenewalConfigurationItems.ValueEquals(other.ScheduledRenewalConfigurationItems)
            && Contract.ValueEquals(other.Contract)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(SiteId);
        hash.AddValue(SubscriptionId);
        hash.AddValue(StartsAt);
        hash.AddValue(EndsAt);
        hash.AddValue(LockInAt);
        hash.AddValue(CreatedAt);
        hash.AddValue(Status);
        hash.AddValue(ScheduledRenewalConfigurationItems);
        hash.AddValue(Contract);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
