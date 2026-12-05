using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.SiteId) && int.TryParse(o.SiteId, out _), "Mindbody:SiteId is not configured (a numeric site id is required).")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Username), "Mindbody:Username is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Password), "Mindbody:Password is not configured.")
            .ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once when the client is first resolved. The API key is asked of
                // configuration on every request so a rotated key needs no restart.
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the total is bounded by MindbodyGateway.Budget
                var baseUrl = configuration[$"{MindbodyOptions.SectionName}:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    options.Server.Default.Production.BaseUrl = baseUrl;
                }
                options.ApiKeyProvider = ct => new System.Threading.Tasks.ValueTask<string?>(
                    configuration[$"{MindbodyOptions.SectionName}:ApiKey"]);
                options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 2 };
                // Requests carry personal data: bodies are never logged, and the logger factory is
                // set explicitly so MINDBODY_PUBLIC_API_LOG cannot force body logging.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    RedactedKeys = new[]
                    {
                        "sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password",
                        "refresh_token", "code", "assertion", "client_assertion",
                        "Password", "Username", "AccessToken", "BirthDate", "MobilePhone", "AddressLine1", "Email",
                    },
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        return services;
    }
}
