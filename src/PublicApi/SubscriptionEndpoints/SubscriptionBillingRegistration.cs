using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionBillingRegistration
{
    public const string Policy = "SubscriptionBilling";

    public static void AddSubscriptionBilling(this WebApplicationBuilder builder,
        AuthenticationBuilder authentication, SymmetricSecurityKey legacyKey, out SymmetricSecurityKey issuingKey)
    {
        var settings = MaxioSettings.Bind(builder.Configuration);
        issuingKey = legacyKey;
        if (settings is not null)
        {
            issuingKey = GetBillingSigningKey(builder, legacyKey);
            builder.Services.AddSingleton(settings);
            builder.Services.AddScoped<SubscriptionBillingService>();
            builder.Services.AddScoped<BillingWriteClaims>();
            builder.Services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain;
                if (!string.IsNullOrEmpty(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }

                options.Timeout = TimeSpan.FromSeconds(6);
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

        // The reference application's legacy token issuer remains compatible with catalog endpoints.
        var billingKey = issuingKey;
        authentication.AddJwtBearer(Policy, options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = billingKey,
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                ValidateIssuer = false,
                ValidateAudience = false
            };
        });
        builder.Services.AddAuthorization(options =>
            options.AddPolicy(Policy, policy => policy.AddAuthenticationSchemes(Policy)
                .RequireAuthenticatedUser().RequireClaim(System.Security.Claims.ClaimTypes.NameIdentifier)));
    }

    private static SymmetricSecurityKey GetBillingSigningKey(WebApplicationBuilder builder,
        SymmetricSecurityKey legacyKey)
    {
        var configured = builder.Configuration["Authentication:SigningKey"];
        if (string.IsNullOrEmpty(configured) && builder.Environment.IsDevelopment())
        {
            return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        }

        if (string.IsNullOrWhiteSpace(configured) || Encoding.UTF8.GetByteCount(configured) < 32)
        {
            throw new InvalidOperationException("Authentication:SigningKey must be a secret of at least 32 bytes when billing is configured.");
        }

        byte[] key = Encoding.UTF8.GetBytes(configured);
        if (CryptographicOperations.FixedTimeEquals(key, legacyKey.Key))
        {
            throw new InvalidOperationException("Authentication:SigningKey must differ from the reference app's legacy key.");
        }

        return new SymmetricSecurityKey(key);
    }
}
