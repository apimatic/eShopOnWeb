using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section (user-secrets, env, ...). No value lives in the repo.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static ServerEnvironment ParseEnvironment(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "eu" => ServerEnvironment.Eu,
            "us" or "sandbox" or "test" or "production" => ServerEnvironment.Us,
            _ => throw new InvalidOperationException(
                "Maxio:Environment is not recognised (expected US or EU).")
        };
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Environment), "Maxio:Environment is not configured. Set it with user-secrets or your secret store.")
            .Validate(s =>
            {
                try { MaxioSettings.ParseEnvironment(s.Environment!); return true; }
                catch (InvalidOperationException) { return false; }
            }, "Maxio:Environment is not recognised (expected US or EU).")
            .ValidateOnStart();

        // Built once, when first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var env = MaxioSettings.ParseEnvironment(s.Environment!);
                options.Environment = env;
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = s.Subdomain!;
                options.Server.Production.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    if (env == ServerEnvironment.Eu) options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                    else options.Server.Production.Us.BaseUrl = s.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<MaxioGateway>();
        services.AddSingleton<Turns>();
        services.AddSingleton<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminPlanService>();
        return services;
    }
}
