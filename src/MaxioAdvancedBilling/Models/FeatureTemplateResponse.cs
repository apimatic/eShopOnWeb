using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record FeatureTemplateResponse
{
    /// <summary>
    /// A feature that can be granted to subscribers, defined once at the site level and then attached to products or components.
    /// </summary>
    [JsonPropertyName("feature")]
    public required FeatureTemplate Feature
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
