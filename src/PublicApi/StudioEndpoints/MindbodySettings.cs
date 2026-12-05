using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The Mindbody settings, bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names every missing key (never a value).</summary>
    public static IEnumerable<string> Missing(MindbodySettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) yield return $"{CONFIG_NAME}:{nameof(ApiKey)}";
        if (string.IsNullOrWhiteSpace(s.SiteId)) yield return $"{CONFIG_NAME}:{nameof(SiteId)}";
        if (string.IsNullOrWhiteSpace(s.Username)) yield return $"{CONFIG_NAME}:{nameof(Username)}";
        if (string.IsNullOrWhiteSpace(s.Password)) yield return $"{CONFIG_NAME}:{nameof(Password)}";
    }
}

/// <summary>Tuning of the studio feature. Bound from the <c>Studio:</c> section; every value has a default.</summary>
public class StudioOptions
{
    public const string CONFIG_NAME = "Studio";

    /// <summary>The total time one inbound request may spend, Mindbody calls included.</summary>
    public int RequestBudgetSeconds { get; set; } = 25;
    /// <summary>Per attempt timeout of a Mindbody call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 6;
    /// <summary>The staff token is re-issued when less than this remains of its life.</summary>
    public int TokenMarginMinutes { get; set; } = 30;
    /// <summary>The most pages one list walks.</summary>
    public int MaxPages { get; set; } = 20;
    public int PageLimit { get; set; } = 100;
    /// <summary>The longest range of days a list may cover.</summary>
    public int MaxRangeDays { get; set; } = 62;
    public int ReferenceCacheMinutes { get; set; } = 10;
    /// <summary>How long a request waits for a concurrent request that holds the same claim.</summary>
    public int ClaimWaitSeconds { get; set; } = 8;
}

/// <summary>Refuses to start the host when a Mindbody credential is missing or blank. Names keys, never values.</summary>
public class MindbodySettingsValidator : Microsoft.Extensions.Options.IValidateOptions<MindbodySettings>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new List<string>(MindbodySettings.Missing(options));
        return missing.Count == 0
            ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
            : Microsoft.Extensions.Options.ValidateOptionsResult.Fail("Mindbody is not configured. Missing or blank: " + string.Join(", ", missing));
    }
}
