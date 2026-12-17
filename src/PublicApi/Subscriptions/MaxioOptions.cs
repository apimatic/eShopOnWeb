using System;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
    public ServerEnvironment Environment { get; set; } = ServerEnvironment.Us;

    public static MaxioOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var options = new MaxioOptions
        {
            ApiKey = Resolve(section["ApiKey"], "MAXIO_API_KEY", configuration),
            Subdomain = Resolve(section["Subdomain"], "MAXIO_SITE_SUBDOMAIN", configuration),
            ProductFamilyHandle = Resolve(section["ProductFamilyHandle"], "MAXIO_DEFAULT_PRODUCT_FAMILY", configuration),
            BaseUrl = string.IsNullOrWhiteSpace(section["BaseUrl"]) ? null : section["BaseUrl"]!.Trim(),
            Environment = ParseEnvironment(configuration["MAXIO_ENVIRONMENT"])
        };

        Validate(options);
        return options;
    }

    private static string Resolve(string? sectionValue, string environmentVariable, IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(sectionValue))
        {
            return sectionValue.Trim();
        }

        var configured = configuration[environmentVariable];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        return System.Environment.GetEnvironmentVariable(environmentVariable)?.Trim() ?? string.Empty;
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            value = System.Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return ServerEnvironment.Us;
        }

        if (string.Equals(value.Trim(), "Us", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        if (string.Equals(value.Trim(), "Eu", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        throw new InvalidOperationException("MAXIO_ENVIRONMENT must be either 'Us' or 'Eu'.");
    }

    private static void Validate(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it in the Maxio configuration section (for example via user-secrets, Maxio__ApiKey, or MAXIO_API_KEY).");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it in the Maxio configuration section (for example via user-secrets, Maxio__Subdomain, or MAXIO_SITE_SUBDOMAIN).");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it in the Maxio configuration section (for example via user-secrets, Maxio__ProductFamilyHandle, or MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        if (options.BaseUrl is not null &&
            (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when set.");
        }
    }
}
