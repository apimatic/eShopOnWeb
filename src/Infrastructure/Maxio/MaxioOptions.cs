using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl.Trim(), UriKind.Absolute);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:BaseUrl or Maxio:Subdomain must be configured.");
        }

        return new Uri($"https://{Subdomain.Trim()}.chargify.com", UriKind.Absolute);
    }

    public Uri BuildUri(string relativePath)
    {
        var baseUri = ResolveBaseUri();
        var normalizedBase = new Uri(baseUri.ToString().TrimEnd('/') + "/", UriKind.Absolute);
        return new Uri(normalizedBase, relativePath.TrimStart('/'));
    }

    public string ResolveApiKey()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey must be configured.");
        }

        return ApiKey.Trim();
    }

    public string ResolveProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle must be configured.");
        }

        return ProductFamilyHandle.Trim();
    }
}

public class MaxioConfigurationException : System.Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}
