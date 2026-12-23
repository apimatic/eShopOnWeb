using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public static MaxioSettings? Bind(IConfiguration configuration)
    {
        var section = configuration.GetSection("Maxio");
        if (!section.Exists())
        {
            return null;
        }

        var settings = section.Get<MaxioSettings>()!;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        }

        if (string.IsNullOrEmpty(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain) ||
                !Regex.IsMatch(settings.Subdomain, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be a valid DNS label when Maxio:BaseUrl is absent.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                 uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS base URL.");
        }

        return settings;
    }
}
