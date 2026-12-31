using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Stops the host from starting with unusable settings. Messages name the key, never its value.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            failures.Add(Missing(nameof(MaxioSettings.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            failures.Add(Missing(nameof(MaxioSettings.ProductFamilyHandle)));
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                failures.Add(Missing(nameof(MaxioSettings.Subdomain)));
            }
            else if (Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns)
            {
                failures.Add($"{Key(nameof(MaxioSettings.Subdomain))} must be the bare site name, not a URL.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUrl)
                 || (baseUrl.Scheme != Uri.UriSchemeHttps && baseUrl.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add($"{Key(nameof(MaxioSettings.BaseUrl))} must be an absolute http(s) URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Key(string property) => $"{MaxioSettings.SectionName}:{property}";

    private static string Missing(string property) =>
        $"{Key(property)} is not configured. Set it with user-secrets, an environment variable or your secret store.";
}
