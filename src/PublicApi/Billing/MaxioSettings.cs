using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section. Values come from configuration only (user-secrets / environment).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured.");

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
            return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");

        if (!string.IsNullOrWhiteSpace(options.Environment) && !TryParseEnvironment(options.Environment, out _))
            return ValidateOptionsResult.Fail("Maxio:Environment must be 'Us' or 'Eu'.");

        if (!string.IsNullOrWhiteSpace(options.BaseUrl) && !Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail("Maxio:BaseUrl must be an absolute URL.");

        return ValidateOptionsResult.Success;
    }

    public static bool TryParseEnvironment(string? value, out bool eu)
    {
        eu = false;
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("us", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase))
        {
            eu = true;
            return true;
        }
        return false;
    }
}
