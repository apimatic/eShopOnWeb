using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionRegistration
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        MapPlainEnvironmentVariables(configuration);
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart(); // refuse to boot on a missing/blank credential, not on the first call

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once when the client is first resolved; a rotated key needs a restart.
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in the service

                // Site and base URL are one switch: BaseUrl wins verbatim, else derive from the subdomain.
                options.Server.Production.Us.Site = string.IsNullOrWhiteSpace(s.Subdomain) ? "unused" : s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .AddHttpMessageHandler(() => new SiteConcurrencyHandler(MaxConcurrentCalls));

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        services.AddScoped<CallerResolver>();
        return services;
    }

    // Deployments that only export the plain variable names still bind; explicit configuration (user-secrets,
    // Maxio__* variables, files) always wins because the fallback only fills keys that are blank.
    private static void MapPlainEnvironmentVariables(IConfiguration configuration)
    {
        var fallback = new System.Collections.Generic.Dictionary<string, string?>();
        void Map(string key, string variable)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) fallback[key] = value;
            }
        }
        Map("Maxio:ApiKey", "MAXIO_API_KEY");
        Map("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Map("Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        if (fallback.Count > 0 && configuration is IConfigurationBuilder builder)
            builder.AddInMemoryCollection(fallback);
    }

    // Maxio allows a handful of concurrent calls per site; stay under it.
    private const int MaxConcurrentCalls = 4;

    private sealed class SiteConcurrencyHandler : DelegatingHandler
    {
        private readonly SemaphoreSlim _gate;
        public SiteConcurrencyHandler(int max) => _gate = new SemaphoreSlim(max, max);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try { return await base.SendAsync(request, ct); }
            finally { _gate.Release(); }
        }
    }
}
