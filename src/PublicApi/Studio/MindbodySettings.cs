using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

internal sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var errors = new List<string>();
        void Need(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors.Add($"{MindbodySettings.SectionName}:{key} is not configured. Set it with user-secrets or your secret store.");
        }
        Need(o.ApiKey, nameof(o.ApiKey));
        Need(o.SiteId, nameof(o.SiteId));
        Need(o.Username, nameof(o.Username));
        Need(o.Password, nameof(o.Password));
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            errors.Add($"{MindbodySettings.SectionName}:BaseUrl must be an absolute URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.AddMindbodyPublicApiClient(options =>
            {
                var section = configuration.GetSection(MindbodySettings.SectionName);
                // Asked on every request: a rotated API key is picked up without a restart.
                options.ApiKeyProvider = ct => new System.Threading.Tasks.ValueTask<string?>(section["ApiKey"]);
                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;
                // Timeout is per attempt; the whole call is bounded by StudioBudget.
                options.Timeout = TimeSpan.FromSeconds(6);
                // Only GETs are resent by the SDK; every write is a POST and is never resent.
                options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(300) };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioReferenceData>();
        services.AddScoped<StudioService>();
        return services;
    }
}
