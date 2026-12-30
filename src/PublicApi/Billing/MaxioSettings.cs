using System;
using System.Collections.Generic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings From(IConfiguration configuration)
        => configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SECTION}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain)) problems.Add($"{SECTION}:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(Environment)) problems.Add($"{SECTION}:Environment is not configured");
        else if (!TryParseEnvironment(Environment, out _)) problems.Add($"{SECTION}:Environment must be US or EU");
        return problems;
    }

    public ServerEnvironment ServerEnvironment
        => TryParseEnvironment(Environment, out var env)
            ? env
            : throw new InvalidOperationException($"{SECTION}:Environment must be US or EU");

    private static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        switch (value?.Trim().ToUpperInvariant())
        {
            case "US": environment = ServerEnvironment.Us; return true;
            case "EU": environment = ServerEnvironment.Eu; return true;
            default: environment = default; return false;
        }
    }
}
