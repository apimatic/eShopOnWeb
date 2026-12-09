using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Validated when the host starts: a missing key or subdomain stops the app instead of
        // surfacing as an AuthSchemeException on the first request.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate().Length == 0,
                "Maxio settings are invalid: check Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment and Maxio:BaseUrl.")
            .ValidateOnStart();

        const string httpClientName = "Maxio";
        services.AddHttpClient(httpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // One long-lived client, built once from the settings when first resolved
        // (a rotated key therefore needs a restart).
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            TryApplyProblems(settings);
            TryParse(settings, out var isEu);

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(20), // per attempt; the endpoints add a 60 s whole-call budget
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            if (isEu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static void TryParse(MaxioSettings s, out bool isEu) => MaxioSettings.TryParseEnvironment(s.Environment, out isEu);

    private static void TryApplyProblems(MaxioSettings s)
    {
        var problems = s.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException(string.Join("; ", problems));
    }
}
