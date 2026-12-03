using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class StudioSettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional: used verbatim as the API base address instead of the public one.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Budget for everything one inbound request does against Mindbody.</summary>
    public int RequestBudgetSeconds { get; set; } = 25;
    /// <summary>Per-attempt timeout of a single Mindbody call.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;
    /// <summary>Page size used when walking Mindbody lists.</summary>
    public int PageSize { get; set; } = 100;
    /// <summary>Most pages read for one list; a list cut short is flagged isPartial.</summary>
    public int MaxPages { get; set; } = 10;
    /// <summary>Widest from..to span, in days, a list request may ask for.</summary>
    public int MaxRangeDays { get; set; } = 366;
    /// <summary>How far ahead (days) the timetable is searched for a class a booking names.</summary>
    public int TimetableDays { get; set; } = 366;

    /// <summary>Throws when any of the four credentials is missing or blank.</summary>
    public void Validate()
    {
        foreach (var (key, value) in new[]
        {
            ("Mindbody:ApiKey", ApiKey), ("Mindbody:SiteId", SiteId),
            ("Mindbody:Username", Username), ("Mindbody:Password", Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"Configuration value '{key}' is missing or blank.");
        }
    }
}
