using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Bound from the "Maxio:" configuration section. No value is hard-coded anywhere.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a required Maxio setting is missing or blank. Messages name keys, never values.</summary>
public sealed class MaxioOptionsValidator : IValidateOptions<MaxioOptions>
{
    public ValidateOptionsResult Validate(string? name, MaxioOptions o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(o.Subdomain))
                failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        else if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri)
                 || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            failures.Add("Maxio:BaseUrl must be an absolute https URL (http only for loopback).");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
