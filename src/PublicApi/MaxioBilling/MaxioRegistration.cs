using System;
using System.Collections.Generic;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var settings = ReadAndValidate(configuration);

        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddSingleton(settings);
        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGateway>();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey,
                Password = "x"
            };
            options.Environment = IsEu(settings.Environment)
                ? ServerEnvironment.Eu
                : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(20);

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                SetBaseUrl(options, settings.Environment, settings.BaseUrl!);
            }
            else
            {
                SetSite(options, settings.Environment, settings.Subdomain);
            }
        });

        return services;
    }

    private static MaxioSettings ReadAndValidate(IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()
                       ?? new MaxioSettings();

        settings.ApiKey = settings.ApiKey?.Trim() ?? string.Empty;
        settings.Subdomain = settings.Subdomain?.Trim() ?? string.Empty;
        settings.Environment = settings.Environment?.Trim() ?? string.Empty;
        settings.BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();

        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            problems.Add("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(settings.Environment))
        {
            problems.Add("Maxio:Environment is not configured.");
        }
        else if (!IsEu(settings.Environment) && !IsUs(settings.Environment))
        {
            problems.Add("Maxio:Environment must be 'US' or 'EU'.");
        }

        if (settings.BaseUrl is null)
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                problems.Add("Maxio:Subdomain is not configured.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            problems.Add("Maxio:BaseUrl must be an absolute URI.");
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The Maxio billing settings are invalid: " + string.Join(" ", problems));
        }

        return settings;
    }

    private static void SetSite(MaxioAdvancedBillingClientOptions options, string environment, string site)
    {
        if (IsEu(environment))
        {
            options.Server.Production.Eu.Site = site;
        }
        else
        {
            options.Server.Production.Us.Site = site;
        }
    }

    private static void SetBaseUrl(MaxioAdvancedBillingClientOptions options, string environment, string baseUrl)
    {
        if (IsEu(environment))
        {
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            options.Server.Production.Us.BaseUrl = baseUrl;
        }
    }

    private static bool IsEu(string? environment) =>
        string.Equals(environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    private static bool IsUs(string? environment) =>
        string.Equals(environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);
}
