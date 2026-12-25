using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record ListSubscriptionGroupsItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("uid")]
    public string? Uid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("scheme")]
    public int? Scheme { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("customer_id")]
    public int? CustomerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("payment_profile_id")]
    public int? PaymentProfileId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subscription_ids")]
    public IReadOnlyList<int>? SubscriptionIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("primary_subscription_id")]
    public int? PrimarySubscriptionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("cancel_at_end_of_period")]
    public bool? CancelAtEndOfPeriod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("account_balances")]
    public SubscriptionGroupBalances? AccountBalances { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("group_type")]
    public GroupType? GroupType { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ListSubscriptionGroupsItem? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && Scheme.ValueEquals(other.Scheme)
            && CustomerId.ValueEquals(other.CustomerId)
            && PaymentProfileId.ValueEquals(other.PaymentProfileId)
            && SubscriptionIds.ValueEquals(other.SubscriptionIds)
            && PrimarySubscriptionId.ValueEquals(other.PrimarySubscriptionId)
            && NextAssessmentAt.ValueEquals(other.NextAssessmentAt)
            && State.ValueEquals(other.State)
            && CancelAtEndOfPeriod.ValueEquals(other.CancelAtEndOfPeriod)
            && AccountBalances.ValueEquals(other.AccountBalances)
            && GroupType.ValueEquals(other.GroupType)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(Scheme);
        hash.AddValue(CustomerId);
        hash.AddValue(PaymentProfileId);
        hash.AddValue(SubscriptionIds);
        hash.AddValue(PrimarySubscriptionId);
        hash.AddValue(NextAssessmentAt);
        hash.AddValue(State);
        hash.AddValue(CancelAtEndOfPeriod);
        hash.AddValue(AccountBalances);
        hash.AddValue(GroupType);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
