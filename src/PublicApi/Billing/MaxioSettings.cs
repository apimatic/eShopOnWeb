using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. No value is hard-coded: supply them through
/// user-secrets in development (<c>dotnet user-secrets set "Maxio:ApiKey" ...</c>) and through the
/// deployment's configuration provider (e.g. <c>Maxio__ApiKey</c> environment variables) elsewhere.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Advanced Billing API key (HTTP Basic username). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain; the API base becomes <c>https://{Subdomain}.chargify.com</c>. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: when set, used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

/// <summary>
/// Startup validation for <see cref="MaxioSettings"/>, run through <c>ValidateOnStart</c> so the host refuses to
/// boot on a missing or malformed value instead of failing on a shopper's first request. Messages name the
/// configuration key and never echo a value.
/// </summary>
public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings settings)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)} is not configured.");

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)} is not configured.");

        if (settings.HasBaseUrlOverride)
        {
            var raw = settings.BaseUrl!.Trim();
            if (raw.Contains('{') || raw.Contains('}'))
            {
                failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} must be a literal URL (no '{{...}}' template tokens).");
            }
            else if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                     || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} must be an absolute https URL (plain http is accepted only for loopback hosts).");
            }
        }
        else if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            failures.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)} is not configured (required when {MaxioSettings.SectionName}:{nameof(MaxioSettings.BaseUrl)} is not set).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
