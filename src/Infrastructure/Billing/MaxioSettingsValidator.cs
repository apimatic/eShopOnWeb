using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Stops the host from starting on incomplete settings. Messages name the key and never the value.</summary>
public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add(Missing(nameof(MaxioSettings.ApiKey)));
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add(Missing(nameof(MaxioSettings.ProductFamilyHandle)));
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                failures.Add(Missing(nameof(MaxioSettings.Subdomain)));
            }
        }
        else if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(MaxioSettings.BaseUrl)} must be an absolute http or https URL.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static string Missing(string key)
        => $"{MaxioSettings.CONFIG_NAME}:{key} is not configured. Set it with user-secrets, an environment variable ({MaxioSettings.CONFIG_NAME}__{key}) or your secret store.";
}
