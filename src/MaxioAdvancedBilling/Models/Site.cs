using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record Site
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("subdomain")]
    public string? Subdomain { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("seller_id")]
    public int? SellerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("non_primary_currencies")]
    public IReadOnlyList<string>? NonPrimaryCurrencies { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("relationship_invoicing_enabled")]
    public bool? RelationshipInvoicingEnabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("schedule_subscription_cancellation_enabled")]
    public bool? ScheduleSubscriptionCancellationEnabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("customer_hierarchy_enabled")]
    public bool? CustomerHierarchyEnabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("whopays_enabled")]
    public bool? WhopaysEnabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("whopays_default_payer")]
    public string? WhopaysDefaultPayer { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("allocation_settings")]
    public AllocationSettings? AllocationSettings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("default_payment_collection_method")]
    public string? DefaultPaymentCollectionMethod { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("organization_address")]
    public OrganizationAddress? OrganizationAddress { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_configuration")]
    public TaxConfiguration? TaxConfiguration { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("net_terms")]
    public NetTerms? NetTerms { get; init; }

    /// <summary>
    /// Whether the site has the multi-frequency billing feature enabled. Only present when relationship invoicing is active.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("multi_frequency_enabled")]
    public bool? MultiFrequencyEnabled { get; init; }

    /// <summary>
    /// Whether the auto-renewals feature is enabled for this site.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("auto_renewals_enabled")]
    public bool? AutoRenewalsEnabled { get; init; }

    /// <summary>
    /// Whether the Billing Portal is enabled for this site.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("portal_enabled")]
    public bool? PortalEnabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("test")]
    public bool? Test { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(Site? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && Name.ValueEquals(other.Name)
            && Subdomain.ValueEquals(other.Subdomain)
            && Currency.ValueEquals(other.Currency)
            && SellerId.ValueEquals(other.SellerId)
            && NonPrimaryCurrencies.ValueEquals(other.NonPrimaryCurrencies)
            && RelationshipInvoicingEnabled.ValueEquals(other.RelationshipInvoicingEnabled)
            && ScheduleSubscriptionCancellationEnabled.ValueEquals(other.ScheduleSubscriptionCancellationEnabled)
            && CustomerHierarchyEnabled.ValueEquals(other.CustomerHierarchyEnabled)
            && WhopaysEnabled.ValueEquals(other.WhopaysEnabled)
            && WhopaysDefaultPayer.ValueEquals(other.WhopaysDefaultPayer)
            && AllocationSettings.ValueEquals(other.AllocationSettings)
            && DefaultPaymentCollectionMethod.ValueEquals(other.DefaultPaymentCollectionMethod)
            && OrganizationAddress.ValueEquals(other.OrganizationAddress)
            && TaxConfiguration.ValueEquals(other.TaxConfiguration)
            && NetTerms.ValueEquals(other.NetTerms)
            && MultiFrequencyEnabled.ValueEquals(other.MultiFrequencyEnabled)
            && AutoRenewalsEnabled.ValueEquals(other.AutoRenewalsEnabled)
            && PortalEnabled.ValueEquals(other.PortalEnabled)
            && Test.ValueEquals(other.Test)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(Name);
        hash.AddValue(Subdomain);
        hash.AddValue(Currency);
        hash.AddValue(SellerId);
        hash.AddValue(NonPrimaryCurrencies);
        hash.AddValue(RelationshipInvoicingEnabled);
        hash.AddValue(ScheduleSubscriptionCancellationEnabled);
        hash.AddValue(CustomerHierarchyEnabled);
        hash.AddValue(WhopaysEnabled);
        hash.AddValue(WhopaysDefaultPayer);
        hash.AddValue(AllocationSettings);
        hash.AddValue(DefaultPaymentCollectionMethod);
        hash.AddValue(OrganizationAddress);
        hash.AddValue(TaxConfiguration);
        hash.AddValue(NetTerms);
        hash.AddValue(MultiFrequencyEnabled);
        hash.AddValue(AutoRenewalsEnabled);
        hash.AddValue(PortalEnabled);
        hash.AddValue(Test);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
