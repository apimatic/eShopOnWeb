using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioRegistration
{
    /// <summary>Per-attempt timeout; the whole-call budget is <see cref="MaxioGateway.CallBudget"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static MaxioSettings AddMaxioBilling(this WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = Validate(settings);

        builder.Services.AddSingleton(settings);
        builder.Services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = AttemptTimeout;
            // The application owns recovery: the SDK never resends a call; reads are re-issued by the app where needed.
            options.Retry = RetryOptions.Disabled();
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        });

        builder.Services.AddScoped<BillingClaims>();
        builder.Services.AddScoped<MaxioGateway>();
        builder.Services.AddScoped<PlanCatalog>();
        builder.Services.AddScoped<ShopperBilling>();
        builder.Services.AddScoped<StaffBilling>();
        return settings;
    }

    /// <summary>Refuses to start when a setting is missing or malformed. Never echoes a value.</summary>
    private static ServerEnvironment Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(s.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");

        var name = s.Environment.Trim();
        if (name.Equals("US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (name.Equals("EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
