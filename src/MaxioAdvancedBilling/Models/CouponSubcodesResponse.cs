using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CouponSubcodesResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_codes")]
    public IReadOnlyList<string>? CreatedCodes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("duplicate_codes")]
    public IReadOnlyList<string>? DuplicateCodes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("invalid_codes")]
    public IReadOnlyList<string>? InvalidCodes { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CouponSubcodesResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return CreatedCodes.ValueEquals(other.CreatedCodes)
            && DuplicateCodes.ValueEquals(other.DuplicateCodes)
            && InvalidCodes.ValueEquals(other.InvalidCodes)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(CreatedCodes);
        hash.AddValue(DuplicateCodes);
        hash.AddValue(InvalidCodes);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
