namespace Microsoft.eShopWeb.Infrastructure;

/// <summary>
/// Bound from the Maxio configuration section. Values come from environment-backed
/// user-secrets; no value is hard-coded in configuration files or source.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim API base address; overrides subdomain-based derivation.</summary>
    public string? BaseUrl { get; set; }

    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured) ||
                (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
            }

            return new Uri(configured.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Either Maxio:Subdomain or Maxio:BaseUrl must be configured.");
        }

        return new Uri($"https://{Subdomain.Trim().ToLowerInvariant()}.chargify.com/", UriKind.Absolute);
    }
}
