using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? Environment { get; set; }

    public string? BaseUrl { get; set; }

    public static MaxioSettings FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"]
        };

        settings.Validate();
        return settings;
    }

    public ServerEnvironment GetServerEnvironment()
    {
        if (!TryParseServerEnvironment(Environment, out var environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment must be either 'US' or 'EU'.");
        }

        return environment;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it in user-secrets or the deployment secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it in user-secrets or the deployment secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not configured. Set it in user-secrets or the deployment secret store before starting the app.");
        }

        if (!TryParseServerEnvironment(Environment, out _))
        {
            throw new InvalidOperationException(
                "Maxio:Environment must be either 'US' or 'EU'.");
        }
    }

    public static bool TryParseServerEnvironment(string? value, out ServerEnvironment environment)
    {
        if (string.Equals(value, "US", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Us;
            return true;
        }

        if (string.Equals(value, "EU", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Eu;
            return true;
        }

        environment = ServerEnvironment.Us;
        return false;
    }
}
