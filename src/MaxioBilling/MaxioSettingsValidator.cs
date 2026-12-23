using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.MaxioBilling;

/// <summary>
/// Run at host start-up (ValidateOnStart): a missing or blank Maxio setting stops the application from
/// starting instead of surfacing on the first shopper's request. Messages name the configuration key and
/// never echo a value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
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

        if (options.HasBaseUrl)
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUrl)
                || (baseUrl.Scheme != Uri.UriSchemeHttps && baseUrl.Scheme != Uri.UriSchemeHttp))
            {
                failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is set but is not an absolute http(s) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            failures.Add(
                $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)} is not configured " +
                $"(it is required unless {MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is set). " + HowToSet);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private const string HowToSet = "Set it via .NET user-secrets, an environment variable or your secret store before starting the app.";

    private static string Missing(string key) => $"{MaxioSettings.SectionName}:{key} is not configured. {HowToSet}";
}
