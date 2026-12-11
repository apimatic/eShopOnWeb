using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Environment variable name -> configuration key; used only when the key is not already configured.
    private static readonly (string Env, string Key)[] EnvMap =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
    };

    /// <summary>
    /// Registers the Maxio SDK client (singleton: options are built once on first resolve, so a rotated
    /// key needs a restart) and the subscription service. Startup fails if settings are missing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfigurationManager configuration)
    {
        foreach (var (env, key) in EnvMap)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
            {
                var value = Environment.GetEnvironmentVariable(env);
                if (!string.IsNullOrWhiteSpace(value)) configuration[key] = value;
            }
        }

        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => MaxioOptions.IsValid(o), "Maxio configuration is invalid or incomplete.")
            .ValidateOnStart();

        // Fail fast with a message that names the missing key (never its value).
        var startup = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
        var problem = MaxioOptions.Validate(startup);
        if (problem is not null) throw new InvalidOperationException(problem);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var m = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()!;
            // Username is the API key; the password is the fixed protocol constant "x".
            options.BasicAuth = new BasicAuthCredentials { Username = m.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in the service
            var us = options.Server.Production.Us;
            if (!string.IsNullOrWhiteSpace(m.BaseUrl)) us.BaseUrl = m.BaseUrl!;
            else us.Site = m.Subdomain!;
            // Request bodies carry customer PII: never log them.
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBilling, MaxioSubscriptionBilling>();
        return services;
    }
}
