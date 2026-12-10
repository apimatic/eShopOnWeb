using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            return ValidateOptionsResult.Fail($"Missing Mindbody settings: {string.Join(", ", missing)}. Set them with user-secrets or configuration.");
        if (!int.TryParse(o.SiteId, out _))
            return ValidateOptionsResult.Fail("Mindbody:SiteId must be a number.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail("Mindbody:BaseUrl must be an absolute URL when set.");
        return ValidateOptionsResult.Success;
    }
}

public static class StudioServiceCollectionExtensions
{
    /// <summary>Total time a shopper's request may take; the app's own retry comes after this.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SECTION);

        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
        {
            var s = section.Get<MindbodySettings>() ?? new MindbodySettings();
            options.ApiKey = s.ApiKey;
            options.Timeout = TimeSpan.FromSeconds(8); // per attempt
            options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl!; // verbatim override
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddMemoryCache();
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioReference>();
        services.AddScoped<StudioService>();
        return services;
    }
}
