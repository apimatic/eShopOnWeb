namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>One shared deadline for everything an endpoint does for one request.</summary>
    public int TotalBudgetSeconds { get; set; } = 25;

    /// <summary>Page cap on every list read.</summary>
    public int MaxPages { get; set; } = 10;

    /// <summary>Cap on the number of session start times one response carries.</summary>
    public int MaxSlots { get; set; } = 5000;

    public int ZoneRefreshHours { get; set; } = 6;
}
