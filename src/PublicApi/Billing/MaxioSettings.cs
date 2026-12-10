using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool UsesEuEnvironment => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        var failures = new System.Collections.Generic.List<string>();

        if (string.IsNullOrWhiteSpace(options.ApiKey))
            failures.Add("Maxio:ApiKey is not configured (set it with dotnet user-secrets or the Maxio__ApiKey environment variable).");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(options.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(options.Subdomain))
            failures.Add("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");

        var env = options.Environment?.Trim();
        if (string.IsNullOrEmpty(env))
            failures.Add("Maxio:Environment is not configured (expected US or EU).");
        else if (!string.Equals(env, "US", StringComparison.OrdinalIgnoreCase)
                 && !string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be US or EU.");

        if (hasBaseUrl && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Maxio:BaseUrl must be an absolute URL when set.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
