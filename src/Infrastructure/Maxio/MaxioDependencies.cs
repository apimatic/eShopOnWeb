using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Registers the Maxio subscription billing integration. Hosts that expose
/// subscription endpoints call this from their service configuration; hosts
/// that don't (e.g. the storefront Web app) are unaffected.
/// </summary>
public static class MaxioDependencies
{
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        // Typed client registered against the interface so consumers depend on
        // the abstraction (AddHttpClient<TClient> alone would only register
        // the concrete type).
        services.AddHttpClient<IMaxioBillingApi, MaxioBillingApi>((serviceProvider, client) =>
        {
            // Resolving the base URL validates the configuration; when keys
            // are missing this throws BillingNotConfiguredException, which
            // surfaces as a 503 on the first request that needs billing.
            var options = serviceProvider
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<MaxioOptions>>().Value;

            client.BaseAddress = options.ResolveBaseUrl();

            // The Billing API cuts off requests at 120 seconds; stay under it.
            client.Timeout = TimeSpan.FromSeconds(110);

            // Billing API authentication: HTTP Basic with the site API key as
            // the username and "x" as the password.
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

        // Scoped (not singleton): the service depends on scoped collaborators
        // (IAppLogger<> is registered scoped), and endpoints resolve it per
        // request anyway. It is stateless, so this costs nothing.
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionService>();
    }
}