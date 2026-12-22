using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi;

/// <summary>
/// Maps the raw MAXIO_* environment variables onto the "Maxio:" configuration keys, but only
/// when the key has not already been configured (e.g. through .NET user-secrets or
/// appsettings). This lets the same build run against a different Maxio site and catalog by
/// changing only the environment — no secret value is ever committed to the repository.
/// </summary>
/// <remarks>
/// The "Maxio:" section keys are the binding contract:
/// <list type="bullet">
/// <item><c>Maxio:ApiKey</c> ← <c>MAXIO_API_KEY</c></item>
/// <item><c>Maxio:Subdomain</c> ← <c>MAXIO_SITE_SUBDOMAIN</c></item>
/// <item><c>Maxio:ProductFamilyHandle</c> ← <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c></item>
/// </list>
/// <c>Maxio:BaseUrl</c> has no environment variable; it is an optional override supplied
/// through user-secrets/appsettings when the API base address must not be derived from the
/// subdomain.
/// </remarks>
internal static class MaxioEnvironmentConfiguration
{
    public static void ApplyEnvironmentVariableFallbacks(IConfigurationBuilder configuration)
    {
        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        var overrides = new List<KeyValuePair<string, string?>>();

        void Map(string environmentVariable, string configurationKey)
        {
            var value = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(((IConfiguration)configuration)[configurationKey]))
            {
                overrides.Add(new KeyValuePair<string, string?>(configurationKey, value));
            }
        }

        Map("MAXIO_API_KEY", "Maxio:ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        Map("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");

        if (overrides.Count > 0)
        {
            // Appended last, so these values win over empty placeholders from appsettings,
            // while values already configured via user-secrets/appsettings (checked above)
            // keep precedence.
            configuration.AddInMemoryCollection(overrides);
        }
    }
}