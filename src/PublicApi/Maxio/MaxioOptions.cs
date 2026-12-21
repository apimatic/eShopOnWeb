using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Values are bound from the
/// <c>Maxio</c> configuration section; the API key is supplied via user-secrets or
/// environment variables and is never part of a checked-in settings file.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim base-address override. When present it is used instead of
    /// deriving an address from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API root used for relative Advanced Billing request paths.
    /// The official US sandbox/production host pattern is https://{subdomain}.chargify.com;
    /// EU sites use https://{subdomain}.ebilling.maxio.com.
    /// </summary>
    public string GetApiBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Normalize(BaseUrl);
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain must be configured when Maxio:BaseUrl is not supplied.");
        }

        var subdomain = Subdomain.Trim().TrimEnd('/');
        if (Uri.TryCreate(subdomain, UriKind.Absolute, out var absolute))
        {
            return Normalize(absolute.ToString());
        }

        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var host = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{subdomain}.{host}/";
    }

    private static string Normalize(string value) => value.Trim().TrimEnd('/') + "/";
}
