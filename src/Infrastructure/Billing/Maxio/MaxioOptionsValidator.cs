using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

internal class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add("Maxio:ApiKey is required.");
        }
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add("Maxio:ProductFamilyHandle is required.");
        }
        if (options.GetBaseAddress() is null)
        {
            failures.Add(string.IsNullOrWhiteSpace(options.BaseUrl)
                ? "Maxio:Subdomain must be the site's subdomain (letters, digits and hyphens), unless Maxio:BaseUrl is set."
                : "Maxio:BaseUrl must be an absolute http(s) URL.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}
