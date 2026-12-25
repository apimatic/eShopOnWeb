using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record ListMrrResponseResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("page")]
    public int? Page { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("per_page")]
    public int? PerPage { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_pages")]
    public int? TotalPages { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("total_entries")]
    public int? TotalEntries { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("currency_symbol")]
    public string? CurrencySymbol { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("movements")]
    public IReadOnlyList<Movement>? Movements { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ListMrrResponseResult? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Page.ValueEquals(other.Page)
            && PerPage.ValueEquals(other.PerPage)
            && TotalPages.ValueEquals(other.TotalPages)
            && TotalEntries.ValueEquals(other.TotalEntries)
            && Currency.ValueEquals(other.Currency)
            && CurrencySymbol.ValueEquals(other.CurrencySymbol)
            && Movements.ValueEquals(other.Movements)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Page);
        hash.AddValue(PerPage);
        hash.AddValue(TotalPages);
        hash.AddValue(TotalEntries);
        hash.AddValue(Currency);
        hash.AddValue(CurrencySymbol);
        hash.AddValue(Movements);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
