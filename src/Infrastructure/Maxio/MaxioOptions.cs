namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. Values are supplied by the deployment
/// (environment variables / user-secrets / secret store) — none is hard-coded here, and no
/// value ever belongs in a repository file.
/// </summary>
public class MaxioOptions
{
    /// <summary>
    /// <c>Maxio:ApiKey</c> — the Maxio Chargify API key. Sent as the HTTP Basic
    /// <c>username</c> (the SDK's password half is the constant <c>"x"</c>, per the SDK map).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// <c>Maxio:Subdomain</c> — the Maxio site subdomain (the sandbox site for development).
    /// Fills the <c>{site}</c> template of the Production/Us base URL
    /// (<c>https://{site}.chargify.com</c>). Ignored when <see cref="BaseUrl"/> is set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// <c>Maxio:ProductFamilyHandle</c> — the product family whose products are offered as
    /// subscription plans. Addressed to the API as <c>handle:{value}</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional override. When set, used verbatim as the API base
    /// address instead of deriving one from <see cref="Subdomain"/>; this is the explicit
    /// lever that keeps test traffic off the live system and allows pointing at any site.
    /// </summary>
    public string? BaseUrl { get; set; }
}