using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Values bound exclusively from the Maxio configuration section. No value is hard-coded:
/// ApiKey, Subdomain and ProductFamilyHandle come from user-secrets populated from the
/// environment; BaseUrl is an optional verbatim override for the API base address.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string ApiKey { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string Subdomain { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}

/// <summary>Fails the host at startup instead of on the first provider call.</summary>
public static class MaxioSettingsValidation
{
    public static void EnsureValid(MaxioSettings settings)
    {
        Require(settings.ApiKey, $"{MaxioSettings.SectionName}:ApiKey");
        Require(settings.Subdomain, $"{MaxioSettings.SectionName}:Subdomain");
        Require(settings.ProductFamilyHandle, $"{MaxioSettings.SectionName}:ProductFamilyHandle");

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            var isHttpUrl = Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
            if (!isHttpUrl)
            {
                throw new InvalidOperationException(
                    $"{MaxioSettings.SectionName}:BaseUrl must be an absolute http or https URL when set.");
            }
        }
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured.");
        }
    }
}
