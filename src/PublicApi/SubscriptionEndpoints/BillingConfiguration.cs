using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public string SiteScope => BaseUrl ?? Subdomain!.ToLowerInvariant();
}

internal static class BillingConfiguration
{
    internal const string AuthenticationScheme = "BillingBearer";

    public static void AddSubscriptionBilling(this IServiceCollection services, MaxioSettings? settings)
    {
        services.AddScoped<SubscriptionBillingService>();
        services.AddScoped<BillingWriteClaims>();
        services.AddScoped<BillingExceptionFilter>();

        if (settings is null)
        {
            return;
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = ServerEnvironment.Us;
            var server = options.Server.Production.Us;
            if (settings.BaseUrl is not null)
            {
                server.BaseUrl = settings.BaseUrl;
            }
            else
            {
                server.Site = settings.Subdomain!;
            }

            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        .RemoveAllLoggers();
    }

    public static MaxioSettings? ReadMaxioSettings(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>();
        if (settings is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        }

        if (settings.BaseUrl is not null)
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS API base address or a loopback HTTP test address.");
            }
        }
        else if (string.IsNullOrWhiteSpace(settings.Subdomain) || settings.Subdomain.Contains('.')
                 || Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns)
        {
            throw new InvalidOperationException("Maxio:Subdomain must be a site subdomain when Maxio:BaseUrl is absent.");
        }

        return settings;
    }

    public static void AddPublicApiAuthentication(this IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment, bool billingConfigured)
    {
        var legacyKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY));
        var signingSecret = configuration["Authentication:SigningKey"];
        if ((signingSecret is null && billingConfigured && !environment.IsDevelopment())
            || (signingSecret is not null && (Encoding.UTF8.GetByteCount(signingSecret) < 32
                || string.IsNullOrWhiteSpace(signingSecret) || signingSecret == AuthorizationConstants.JWT_SECRET_KEY)))
        {
            throw new InvalidOperationException("Authentication:SigningKey must be set to a private key of at least 32 bytes.");
        }

        var billingKey = new SymmetricSecurityKey(signingSecret is null
            ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(signingSecret));
        services.AddSingleton(billingKey);

        services.AddAuthentication(options => options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options => ConfigureBearer(options, legacyKey, billingKey))
            .AddJwtBearer(AuthenticationScheme, options => ConfigureBearer(options, billingKey));
    }

    private static void ConfigureBearer(JwtBearerOptions options, params SecurityKey[] keys)
    {
        options.RequireHttpsMetadata = false;
        options.SaveToken = true;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys,
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            ValidateIssuer = false,
            ValidateAudience = false
        };
    }
}
