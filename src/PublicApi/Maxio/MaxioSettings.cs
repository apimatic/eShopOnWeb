using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section (user-secrets / deployment configuration).</summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers the Maxio client (singleton), the claim store and the billing service. Fails fast on bad settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        if (hasBaseUrl && !Uri.TryCreate(settings.BaseUrl!.Replace("{site}", "site"), UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");

        ServerEnvironment environment;
        if (string.IsNullOrWhiteSpace(settings.Environment) || settings.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Us;
        else if (settings.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Eu;
        else
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in MaxioBilling
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            var isUs = environment == ServerEnvironment.Us;
            if (hasBaseUrl)
            {
                // Used verbatim as the API base address.
                if (isUs) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                else options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                if (isUs) options.Server.Production.Us.Site = settings.Subdomain!;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        var useInMemory = configuration["UseOnlyInMemoryDatabase"] != null && bool.Parse(configuration["UseOnlyInMemoryDatabase"]!);
        services.AddDbContext<MaxioClaimContext>(o =>
        {
            if (useInMemory) o.UseInMemoryDatabase("MaxioClaims");
            else o.UseSqlServer(configuration.GetConnectionString("CatalogConnection"));
        });
        services.AddScoped<MaxioClaims>();
        services.AddScoped<MaxioBilling>();
        return services;
    }
}
