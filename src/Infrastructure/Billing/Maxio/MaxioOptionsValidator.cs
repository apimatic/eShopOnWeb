using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Validates <see cref="MaxioOptions"/> when the options are first resolved, so the
/// application still starts without Maxio configured (the rest of the API keeps
/// working) but every billing call fails fast with an actionable message.
/// </summary>
public class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"'{MaxioOptions.SectionName}:ApiKey' must be configured (the Maxio API key).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"'{MaxioOptions.SectionName}:ProductFamilyHandle' must be configured (the product family that contains the plans).");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add($"Either '{MaxioOptions.SectionName}:BaseUrl' or '{MaxioOptions.SectionName}:Subdomain' must be configured.");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}