using System.Threading.Tasks;
using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The <c>Maxio:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Returns the reason the settings are unusable, or null. Never echoes a value.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Maxio:ApiKey is not configured (set it with dotnet user-secrets or configuration).";
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            return "Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).";
        if (!TryParseEnvironment(out _)) return "Maxio:Environment is not a recognised value (us, eu, sandbox, test, production).";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not an absolute URL.";
        return null;
    }

    public bool TryParseEnvironment(out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        switch ((Environment ?? "").Trim().ToLowerInvariant())
        {
            // The SDK declares no sandbox environment: sandbox traffic is isolated by the sandbox site + its key.
            case "": case "us": case "sandbox": case "test": case "production": return true;
            case "eu": environment = ServerEnvironment.Eu; return true;
            default: return false;
        }
    }

    public bool IsSandbox => (Environment ?? "").Trim().ToLowerInvariant() is "sandbox" or "test";
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-request budget is enforced in <see cref="MaxioGateway"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddMaxio(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when the settings are unusable.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate() is null, "Maxio settings are invalid; see Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHostedService<MaxioStartupCheck>();

        // The options are built once, when the client is first resolved (rotation needs a restart).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                if (s.Validate() is { } problem) throw new InvalidOperationException(problem);
                s.TryParseEnvironment(out var env);
                options.Environment = env;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
                var hasOverride = !string.IsNullOrWhiteSpace(s.BaseUrl);
                if (env == ServerEnvironment.Eu)
                {
                    if (hasOverride) options.Server.Production.Eu.BaseUrl = s.BaseUrl!; // verbatim
                    else options.Server.Production.Eu.Site = s.Subdomain!;
                }
                else
                {
                    if (hasOverride) options.Server.Production.Us.BaseUrl = s.BaseUrl!; // verbatim
                    else options.Server.Production.Us.Site = s.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddHttpContextAccessor();
        services.AddScoped<MaxioGateway>();
        return services;
    }
}

/// <summary>Forces the client to be built at startup so a bad setting stops the host.</summary>
public sealed class MaxioStartupCheck : IHostedService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioStartupCheck> _logger;
    public MaxioStartupCheck(MaxioAdvancedBillingClient client, ILogger<MaxioStartupCheck> logger) { _client = client; _logger = logger; }
    public Task StartAsync(System.Threading.CancellationToken cancellationToken)
    {
        _logger.LogInformation("Maxio client ready.");
        return Task.CompletedTask;
    }
    public Task StopAsync(System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;
}
