using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. No value is hard-coded: supply them via
/// user-secrets in development and via environment variables (<c>Maxio__ApiKey</c>, …) or a secret
/// store elsewhere.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (sent as the Basic-auth user name). Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain; the API base address is derived from it unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrlOverride => !string.IsNullOrWhiteSpace(BaseUrl);

    /// <summary>
    /// Every configuration problem, naming the key to set and never echoing a value. Empty when the
    /// settings are usable.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            problems.Add($"{SectionName}:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            problems.Add($"{SectionName}:ProductFamilyHandle is not configured.");
        }

        if (HasBaseUrlOverride)
        {
            // The API key travels in every request, so plain http is allowed only to a loopback host (a local mock).
            if (!Uri.TryCreate(BaseUrl!.Trim(), UriKind.Absolute, out var uri)
                || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            {
                problems.Add($"{SectionName}:BaseUrl must be an absolute https URL (http is accepted only for a loopback host).");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            problems.Add($"{SectionName}:Subdomain is not configured (required unless {SectionName}:BaseUrl is set).");
        }

        return problems;
    }
}
