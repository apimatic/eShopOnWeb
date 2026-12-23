using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settings of the Maxio Advanced Billing site, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Replaces the address derived from <see cref="Subdomain"/>, e.g. for an EU-hosted site.</summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;

        // HttpClient drops the last path segment of a base address without a trailing slash.
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }
}

public class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            return Missing(nameof(MaxioOptions.ApiKey));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            return Missing(nameof(MaxioOptions.ProductFamilyHandle));
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                return Missing(nameof(MaxioOptions.Subdomain));
            }

            return Uri.CheckHostName(options.Subdomain) == UriHostNameType.Dns && !options.Subdomain.Contains('.')
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.Subdomain)} must be the bare site subdomain.");
        }

        return Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{MaxioOptions.SectionName}:{nameof(MaxioOptions.BaseUrl)} must be an absolute http(s) URL.");
    }

    private static ValidateOptionsResult Missing(string key)
        => ValidateOptionsResult.Fail($"{MaxioOptions.SectionName}:{key} is not configured.");
}
