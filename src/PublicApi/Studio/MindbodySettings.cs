using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override; when set it is the API base address, verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total time one inbound request may spend, remedies included.</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(20);

    public List<string> Missing()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add(SectionName + ":ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add(SectionName + ":SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add(SectionName + ":Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add(SectionName + ":Password");
        return missing;
    }
}
