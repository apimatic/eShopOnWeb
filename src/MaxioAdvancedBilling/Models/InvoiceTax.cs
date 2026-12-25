using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record InvoiceTax
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("uid")]
    public string? Uid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("source_type")]
    public ProformaInvoiceTaxSourceType? SourceType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("source_id")]
    public int? SourceId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("percentage")]
    public string? Percentage { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("taxable_amount")]
    public string? TaxableAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_amount")]
    public string? TaxAmount { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("transaction_id")]
    public int? TransactionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("line_item_breakouts")]
    public IReadOnlyList<InvoiceTaxBreakout>? LineItemBreakouts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_component_breakouts")]
    public IReadOnlyList<InvoiceTaxComponentBreakout>? TaxComponentBreakouts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("eu_vat")]
    public bool? EuVat { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_exempt_amount")]
    public string? TaxExemptAmount { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(InvoiceTax? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && Title.ValueEquals(other.Title)
            && Description.ValueEquals(other.Description)
            && SourceType.ValueEquals(other.SourceType)
            && SourceId.ValueEquals(other.SourceId)
            && Percentage.ValueEquals(other.Percentage)
            && TaxableAmount.ValueEquals(other.TaxableAmount)
            && TaxAmount.ValueEquals(other.TaxAmount)
            && TransactionId.ValueEquals(other.TransactionId)
            && LineItemBreakouts.ValueEquals(other.LineItemBreakouts)
            && TaxComponentBreakouts.ValueEquals(other.TaxComponentBreakouts)
            && EuVat.ValueEquals(other.EuVat)
            && Type.ValueEquals(other.Type)
            && TaxExemptAmount.ValueEquals(other.TaxExemptAmount)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(Title);
        hash.AddValue(Description);
        hash.AddValue(SourceType);
        hash.AddValue(SourceId);
        hash.AddValue(Percentage);
        hash.AddValue(TaxableAmount);
        hash.AddValue(TaxAmount);
        hash.AddValue(TransactionId);
        hash.AddValue(LineItemBreakouts);
        hash.AddValue(TaxComponentBreakouts);
        hash.AddValue(EuVat);
        hash.AddValue(Type);
        hash.AddValue(TaxExemptAmount);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
