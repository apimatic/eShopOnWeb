namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }

    /// <summary>Optional override; when set it is used verbatim for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }
}
