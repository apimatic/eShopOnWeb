using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey). Never stored in the repository.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Product family handle that holds the offered plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address override (Maxio:BaseUrl). Used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            failures.Add("Maxio:ApiKey is not configured (set it via user-secrets or the MAXIO_API_KEY environment variable mapping).");
        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(options.Subdomain) && string.IsNullOrWhiteSpace(options.BaseUrl))
            failures.Add("Either Maxio:Subdomain or Maxio:BaseUrl must be configured.");
        if (!string.IsNullOrWhiteSpace(options.BaseUrl)
            && !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
