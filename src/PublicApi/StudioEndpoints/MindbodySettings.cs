using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The Mindbody: configuration section. No value is hard-coded; secrets come from user-secrets / environment.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var bad = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) bad.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) bad.Add("Mindbody:SiteId");
        else if (!int.TryParse(o.SiteId, out _)) bad.Add("Mindbody:SiteId (must be an integer)");
        if (string.IsNullOrWhiteSpace(o.Username)) bad.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) bad.Add("Mindbody:Password");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            bad.Add("Mindbody:BaseUrl (must be an absolute http(s) URL when set)");
        return bad.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings missing or invalid: " + string.Join(", ", bad));
    }
}

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        // Options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddSingleton<MindbodyPublicApiClient>(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = s.ApiKey,
                Timeout = TimeSpan.FromSeconds(8), // per attempt; the whole call is bounded by Converge.Budget / StudioGateway
                Logging = new MindbodyPublicApi.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl!;
            var http = new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            return new MindbodyPublicApiClient(http, options);
        });
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<Converge>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioService>();
        return services;
    }
}

public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string reason) : base(reason) { Status = status; }
}
