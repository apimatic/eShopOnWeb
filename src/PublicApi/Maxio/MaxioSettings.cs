using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Binds the "Maxio:" configuration section. No value is defaulted or hard-coded here.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the reasons these settings cannot be used; empty when they are valid.</summary>
    public static string[] Validate(MaxioSettings s)
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            problems.Add("Maxio:ApiKey is not configured (set it with user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(s.Subdomain))
            problems.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(s.Environment))
            problems.Add("Maxio:Environment is not configured.");
        else if (ResolveEnvironment(s.Environment) is null)
            problems.Add("Maxio:Environment must be one of the environments the SDK declares (US or EU).");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            problems.Add("Maxio:BaseUrl, when set, must be an absolute URL.");
        return problems.ToArray();
    }

    public static ServerEnvironment? ResolveEnvironment(string? value) =>
        ServerEnvironment.TryGetKnownValue(value?.Trim().ToUpperInvariant(), out var env) ? env : null;
}
