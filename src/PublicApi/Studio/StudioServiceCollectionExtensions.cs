using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a Mindbody setting is missing or blank.
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(o => MindbodyOptions.Validate(o, out _), "Mindbody settings are missing or invalid")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Read on every request, so a rotated Mindbody:ApiKey takes effect without a restart.
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(
                    string.IsNullOrWhiteSpace(configuration["Mindbody:ApiKey"]) ? null : configuration["Mindbody:ApiKey"]);
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the services bound the whole call
                options.Retry = new RetryOptions { MaxRetries = 2 };
                var baseUrl = configuration["Mindbody:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl; // used verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}

internal sealed class MindbodyOptionsValidator : IValidateOptions<MindbodyOptions>
{
    public ValidateOptionsResult Validate(string? name, MindbodyOptions options) =>
        MindbodyOptions.Validate(options, out var error) ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
}
