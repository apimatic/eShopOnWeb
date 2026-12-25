using System;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record UpdateFeatureTemplateRequest
{
    /// <summary>
    /// <c>key</c> cannot be changed once set. <c>kind</c> cannot be changed once any feature catalog item has been created from this template.
    /// </summary>
    [JsonPropertyName("feature")]
    public required FeatureUpdateFeatureTemplateRequest Feature
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];
}
