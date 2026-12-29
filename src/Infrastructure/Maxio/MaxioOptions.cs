using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt HTTP timeout.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;
    /// <summary>Budget for one whole inbound operation (all provider calls it makes).</summary>
    public int RequestBudgetSeconds { get; set; } = 40;

    /// <summary>Throws at startup when a required value is blank. Never echoes a value.</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:{nameof(Subdomain)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Maxio billing is not configured; set the following configuration keys (user-secrets or environment): "
                + string.Join(", ", missing));

        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");

        if (AttemptTimeoutSeconds <= 0 || RequestBudgetSeconds <= 0)
            throw new InvalidOperationException($"{SectionName}: timeouts must be positive.");
    }
}
