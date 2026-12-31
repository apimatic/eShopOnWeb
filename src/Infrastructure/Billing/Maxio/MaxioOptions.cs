using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SECTION_NAME = "Maxio";

    /// <summary>API key of the Maxio site. Secret: supply through user-secrets, a vault or the environment.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Subdomain of the Maxio site. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address, used as-is instead of the one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // Without the trailing slash, relative request paths would replace the last segment of a base path.
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }
}

public partial class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            return Missing(nameof(options.ApiKey));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            return Missing(nameof(options.ProductFamilyHandle));
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail($"{MaxioOptions.SECTION_NAME}:{nameof(options.BaseUrl)} must be an absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            return Missing(nameof(options.Subdomain));
        }

        // The API key is sent to this host, so do not let a stray value redirect it elsewhere.
        return SubdomainPattern().IsMatch(options.Subdomain)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{MaxioOptions.SECTION_NAME}:{nameof(options.Subdomain)} must be a bare subdomain, not a host name or URL.");
    }

    private static ValidateOptionsResult Missing(string key) =>
        ValidateOptionsResult.Fail($"{MaxioOptions.SECTION_NAME}:{key} is not configured.");

    [GeneratedRegex(@"\A[A-Za-z0-9-]+\z")]
    private static partial Regex SubdomainPattern();
}
