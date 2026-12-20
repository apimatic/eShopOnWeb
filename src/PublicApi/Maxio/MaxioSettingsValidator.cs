using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Fails fast at startup when the Maxio integration cannot be configured. No credential
/// values are included in error messages.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            failures.Add($"{MaxioSettings.SectionName}:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            failures.Add($"{MaxioSettings.SectionName}:Subdomain is required when BaseUrl is not set.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            failures.Add($"{MaxioSettings.SectionName}:ProductFamilyHandle is required.");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
            && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri) || !baseUri.IsAbsoluteUri))
        {
            failures.Add($"{MaxioSettings.SectionName}:BaseUrl must be an absolute URI when set.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
