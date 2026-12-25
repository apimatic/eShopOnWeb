using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri ValidateAndGetBaseUri()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Contains(':') || ApiKey.Contains('\r') || ApiKey.Contains('\n'))
            throw new InvalidOperationException("Maxio:ApiKey must be a valid nonempty HTTP Basic username.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");

        string value;
        if (BaseUrl != null)
        {
            if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl != BaseUrl.Trim())
                throw new InvalidOperationException("Maxio:BaseUrl must be a valid absolute URL.");
            value = BaseUrl;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Subdomain) ||
                !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z", RegexOptions.CultureInvariant))
                throw new InvalidOperationException("Maxio:Subdomain must be a single valid DNS label.");
            value = $"https://{Subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS URL without credentials, query or fragment (HTTP is allowed only on loopback).");

        // A trailing slash preserves an override's entire path when resolving relative API paths.
        return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioClient(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection("Maxio"));
        // Disable redirects so Basic credentials can never follow a server-controlled redirect.
        // This private client has no logging or automatic retry handlers.
        services.AddSingleton<IMaxioClient>(sp => new MaxioClient(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }),
            sp.GetRequiredService<IOptions<MaxioOptions>>()));
        return services;
    }
}
