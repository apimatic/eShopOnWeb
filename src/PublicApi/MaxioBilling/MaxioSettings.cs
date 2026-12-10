using System;
using System.Collections.Generic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    private static readonly Dictionary<string, ServerEnvironment> EnvironmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["us"] = ServerEnvironment.Us,
        ["eu"] = ServerEnvironment.Eu,
        // Maxio test (sandbox) sites live on the same hosts as the US/production group.
        ["sandbox"] = ServerEnvironment.Us,
        ["test"] = ServerEnvironment.Us,
        ["production"] = ServerEnvironment.Us,
        ["live"] = ServerEnvironment.Us,
    };

    /// <summary>Throws (so that the host refuses to start) when a required setting is missing or blank.</summary>
    public ServerEnvironment ValidateAndGetEnvironment()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        if (!EnvironmentNames.TryGetValue(Environment.Trim(), out var env))
            throw new InvalidOperationException("Maxio:Environment is not recognised. Use one of: " + string.Join(", ", EnvironmentNames.Keys));
        return env;
    }
}
