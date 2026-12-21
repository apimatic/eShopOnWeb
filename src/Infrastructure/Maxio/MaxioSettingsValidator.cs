using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Fails fast at startup when the Maxio integration cannot be configured.
/// Never includes secret values in validation messages.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{SectionPath(nameof(MaxioSettings.ApiKey))} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            failures.Add($"{SectionPath(nameof(MaxioSettings.ProductFamilyHandle))} is required.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add($"{SectionPath(nameof(MaxioSettings.Subdomain))} is required when {SectionPath(nameof(MaxioSettings.BaseUrl))} is not set.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);

        static string SectionPath(string key) => $"{MaxioSettings.SectionName}:{key}";
    }
}
