using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Stops the host from starting with incomplete settings. Messages name the key, never its value.</summary>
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
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is not an absolute http(s) URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Missing(string key) =>
        $"{MaxioSettings.SectionName}:{key} is not configured. Set it through user-secrets, an environment variable " +
        $"({MaxioSettings.SectionName}__{key}) or your secret store.";
}
