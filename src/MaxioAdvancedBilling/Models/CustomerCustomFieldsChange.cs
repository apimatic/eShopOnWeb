using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record CustomerCustomFieldsChange
{
    [JsonPropertyName("before")]
    public required IReadOnlyList<InvoiceCustomField> Before
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonPropertyName("after")]
    public required IReadOnlyList<InvoiceCustomField> After
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(CustomerCustomFieldsChange? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Before.ValueEquals(other.Before)
            && After.ValueEquals(other.After)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Before);
        hash.AddValue(After);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
