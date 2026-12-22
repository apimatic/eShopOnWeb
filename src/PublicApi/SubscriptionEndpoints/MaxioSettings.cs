using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. Secret values are supplied by the
/// deployment environment (user-secrets in Development, <c>Maxio__*</c> environment
/// variables elsewhere) — never committed to the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Chargify API key — the Basic-auth username. Bound from <c>Maxio:ApiKey</c>.</summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ApiKey is not configured. Set it via environment variable, user-secrets, or your secret store before starting the app.")]
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain used to derive the API base URL. Bound from <c>Maxio:Subdomain</c>.</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the API base address instead of
    /// deriving one from <see cref="Subdomain"/>. Bound from <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Handle of the Maxio product family whose products are the subscribable plans.
    /// Bound from <c>Maxio:ProductFamilyHandle</c>.
    /// </summary>
    [Required(AllowEmptyStrings = false, ErrorMessage = "Maxio:ProductFamilyHandle is not configured. Set it via environment variable, user-secrets, or your secret store before starting the app.")]
    public string? ProductFamilyHandle { get; set; }

    /// <summary>True when the settings carry everything the SDK client needs to be constructed.</summary>
    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        !string.IsNullOrWhiteSpace(ProductFamilyHandle) &&
        (!string.IsNullOrWhiteSpace(Subdomain) || !string.IsNullOrWhiteSpace(BaseUrl));
}