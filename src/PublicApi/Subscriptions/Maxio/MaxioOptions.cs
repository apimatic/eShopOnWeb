using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Every value comes from the
/// <c>Maxio</c> configuration section (populated from user-secrets in development).
/// The server templates below are the ones declared by the bundled OpenAPI document.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    // Spec: x-server-configuration.default-environment (used only when no override is set).
    private const string DefaultEnvironment = "US";
    private const string UsProductionServer = "https://{site}.chargify.com";
    private const string EuProductionServer = "https://{site}.ebilling.maxio.com";

    private static readonly Regex SitePattern = new("^[a-z0-9][a-z0-9-]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional base-address override. When set it is used instead of the spec server template.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Spec environment whose production server template is used when <see cref="BaseUrl"/> is empty.</summary>
    public string Environment { get; set; } = DefaultEnvironment;

    public bool TryResolveBaseAddress(out Uri? baseAddress, out string? error)
    {
        baseAddress = null;
        error = null;

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            error = "Maxio:ApiKey is not configured.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var configured)
                || (configured.Scheme != Uri.UriSchemeHttps && configured.Scheme != Uri.UriSchemeHttp))
            {
                error = "Maxio:BaseUrl must be an absolute http or https URL.";
                return false;
            }

            // A base address must end in '/' so relative API paths resolve beneath it.
            baseAddress = new Uri(configured.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
            return true;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            error = "Maxio:Subdomain is not configured (or set Maxio:BaseUrl).";
            return false;
        }

        var site = Subdomain.Trim();
        if (!SitePattern.IsMatch(site))
        {
            error = "Maxio:Subdomain contains characters that are not valid in a Maxio site hostname.";
            return false;
        }

        var environment = string.IsNullOrWhiteSpace(Environment) ? DefaultEnvironment : Environment.Trim();
        var template = environment.ToUpperInvariant() switch
        {
            "US" => UsProductionServer,
            "EU" => EuProductionServer,
            _ => null
        };

        if (template is null)
        {
            error = $"Maxio:Environment '{environment}' has no production server in the Maxio OpenAPI specification (expected US or EU).";
            return false;
        }

        baseAddress = new Uri(template.Replace("{site}", site, StringComparison.Ordinal), UriKind.Absolute);
        return true;
    }

    public bool HasProductFamily => !string.IsNullOrWhiteSpace(ProductFamilyHandle);
}
