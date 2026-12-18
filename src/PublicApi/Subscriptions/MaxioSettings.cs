using System;
using System.Collections.Generic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
    public string? Environment { get; set; }

    public static MaxioSettings Load(ConfigurationManager configuration)
    {
        var missingValues = new Dictionary<string, string?>();
        AddEnvironmentFallback(configuration, missingValues, "Maxio:ApiKey", "MAXIO_API_KEY");
        AddEnvironmentFallback(configuration, missingValues, "Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        AddEnvironmentFallback(configuration, missingValues, "Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        AddEnvironmentFallback(configuration, missingValues, "Maxio:Environment", "MAXIO_ENVIRONMENT");
        if (missingValues.Count > 0)
        {
            configuration.AddInMemoryCollection(missingValues);
        }

        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    public ServerEnvironment ResolveEnvironment()
    {
        if (string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        return ServerEnvironment.Us;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets, environment variables, or the deployment secret store.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured. Set it with user-secrets, environment variables, or the deployment secret store.");
        }

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
            {
                throw new InvalidOperationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl instead). Set it with user-secrets, environment variables, or the deployment secret store.");
            }
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when configured.");
        }

        if (!string.IsNullOrWhiteSpace(Environment) &&
            !string.Equals(Environment, "Us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment, "Eu", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be either 'Us' or 'Eu' when configured.");
        }
    }

    private static void AddEnvironmentFallback(
        ConfigurationManager configuration,
        IDictionary<string, string?> additions,
        string configurationKey,
        string environmentVariable)
    {
        if (!string.IsNullOrWhiteSpace(configuration[configurationKey]))
        {
            return;
        }

        var value = System.Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            additions[configurationKey] = value;
        }
    }
}
