using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, it is the API base address and <see cref="Subdomain"/> is not used to build one.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>Messages name the setting to fix and never contain a value.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add(NotConfigured(nameof(MaxioSettings.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add(NotConfigured(nameof(MaxioSettings.ProductFamilyHandle)));
        }

        if (options.HasBaseUrl)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(MaxioSettings.BaseUrl)} must be an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add(NotConfigured(nameof(MaxioSettings.Subdomain)));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string NotConfigured(string key) =>
        $"{MaxioSettings.CONFIG_NAME}:{key} is not configured. Set it through user-secrets, an environment variable or your secret store.";
}
