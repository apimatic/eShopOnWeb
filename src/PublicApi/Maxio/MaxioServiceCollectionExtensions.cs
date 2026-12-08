using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // The host refuses to start when a Maxio setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => MaxioSettings.Validate(s) is null, "Maxio settings are incomplete (check Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment)")
            .ValidateOnStart();

        // The options are built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
            var problem = MaxioSettings.Validate(settings);
            if (problem is not null) throw new InvalidOperationException(problem);

            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by MaxioGateway
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };

            var us = string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase);
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
            if (us)
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<IMaxioOperationClaimStore, MaxioOperationClaimStore>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<PlanService>();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
