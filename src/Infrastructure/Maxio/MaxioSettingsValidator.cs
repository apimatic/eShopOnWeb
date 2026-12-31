using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(options.ApiKey)} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(options.ProductFamilyHandle)} is required.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(options.BaseUrl)} must be an absolute http(s) URL.");
            }
        }
        else if (!Regex.IsMatch(options.Subdomain ?? string.Empty, "^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$"))
        {
            // Checked strictly because it decides which host receives the API key.
            failures.Add($"{MaxioSettings.CONFIG_NAME}:{nameof(options.Subdomain)} must be a valid subdomain when {nameof(options.BaseUrl)} is not set.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}
