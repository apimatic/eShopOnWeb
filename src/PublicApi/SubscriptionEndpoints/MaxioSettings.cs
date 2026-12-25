using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(Subdomain)) throw new InvalidOperationException("Maxio:Subdomain is required.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (BaseUrl is not null && !string.IsNullOrWhiteSpace(BaseUrl) &&
            (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
    }
}
