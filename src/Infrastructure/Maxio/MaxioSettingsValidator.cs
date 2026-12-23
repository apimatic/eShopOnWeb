using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{Key(nameof(options.ApiKey))} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{Key(nameof(options.ProductFamilyHandle))} is required.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{Key(nameof(options.BaseUrl))} must be an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrEmpty(options.Subdomain)
            || !options.Subdomain.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            // Anything else could redirect the API key to a different host.
            failures.Add($"{Key(nameof(options.Subdomain))} must be a site subdomain (letters, digits and dashes) when {Key(nameof(options.BaseUrl))} is not set.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    private static string Key(string property) => $"{MaxioSettings.CONFIG_NAME}:{property}";
}
