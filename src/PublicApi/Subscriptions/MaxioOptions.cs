using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
    public string? Environment { get; set; }

    public ServerEnvironment ResolveServerEnvironment()
    {
        return string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it via environment variables, user-secrets, or the deployment's secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it via environment variables, user-secrets, or the deployment's configuration before starting the app.");
        }

        var hasBaseUrl = !string.IsNullOrWhiteSpace(BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set Maxio:Subdomain or Maxio:BaseUrl before starting the app.");
        }

        if (hasBaseUrl && !IsValidBaseUrl(BaseUrl))
        {
            throw new InvalidOperationException(
                "Maxio:BaseUrl must be an absolute http or https URL.");
        }
    }

    public static bool IsValidBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
