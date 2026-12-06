using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceExtensions
{
    /// <summary>Maxio's Basic auth takes the API key as the username and a constant password.</summary>
    private const string BasicAuthPassword = "x";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.SectionName)).ValidateOnStart();

        // the settings are read straight from configuration: the client options are built once, when the
        // singleton client is first resolved, so a rotated key needs a restart
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                Configure(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingClaims>();
        services.AddScoped<BillingService>();
        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        MaxioSettingsValidator.TryParseEnvironment(settings.Environment, out var eu);
        options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BasicAuthPassword };
        options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in BillingService

        var subdomain = settings.Subdomain ?? "";
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        if (eu)
        {
            if (subdomain.Length > 0) options.Server.Production.Eu.Site = subdomain;
            if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            if (subdomain.Length > 0) options.Server.Production.Us.Site = subdomain;
            if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
        }
    }
}
