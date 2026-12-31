using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

internal class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{MaxioOptions.SectionName}:{nameof(options.ApiKey)} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{MaxioOptions.SectionName}:{nameof(options.ProductFamilyHandle)} is required.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioOptions.SectionName}:{nameof(options.BaseUrl)} must be an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrEmpty(options.Subdomain) || !options.Subdomain.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            failures.Add($"{MaxioOptions.SectionName}:{nameof(options.Subdomain)} must be the site's subdomain (letters, digits and hyphens) unless {nameof(options.BaseUrl)} is set.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}
