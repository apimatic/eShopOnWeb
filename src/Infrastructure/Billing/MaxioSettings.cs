using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Secret: supply it through user-secrets, an environment variable or a secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, it is the API base address, instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Stops the host from starting on unusable settings. Messages name keys, never values.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    private static readonly Regex HostLabel =
        new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add("Maxio:BaseUrl must be an absolute http or https URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain is not configured, and Maxio:BaseUrl is not set either.");
        }
        else if (!HostLabel.IsMatch(options.Subdomain))
        {
            failures.Add("Maxio:Subdomain must be the site's subdomain only, not a host name or URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
