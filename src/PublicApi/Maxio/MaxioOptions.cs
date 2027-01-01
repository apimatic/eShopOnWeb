using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw BillingException.Unavailable("Subscription billing is not configured.");
        }

        if (!string.IsNullOrEmpty(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) &&
                address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }

            throw BillingException.Unavailable("The subscription billing base URL is invalid.");
        }

        if (Subdomain is null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
        {
            throw BillingException.Unavailable("The subscription billing site is invalid.");
        }

        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}

internal static class MaxioRegistration
{
    internal static void AddMaxioBilling(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<MaxioOptions>(builder.Configuration.GetSection("Maxio"));
        builder.Services.AddScoped<SubscriptionBilling>();
        builder.Services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();

        builder.Services.AddAuthorization(options => options.AddPolicy(SubscriptionBilling.ShopperPolicy, policy =>
        {
            policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(ClaimTypes.NameIdentifier);
        }));

        if (!builder.Environment.IsDevelopment() &&
            !string.IsNullOrWhiteSpace(builder.Configuration["Maxio:ApiKey"]))
        {
            var signingKey = IdentityTokenClaimService.GetSigningKey(builder.Configuration);
            if (string.IsNullOrWhiteSpace(signingKey) || signingKey == AuthorizationConstants.JWT_SECRET_KEY ||
                Encoding.UTF8.GetByteCount(signingKey) < 32)
            {
                throw new InvalidOperationException("Set Jwt:SigningKey to a private key of at least 32 bytes to enable billing.");
            }
        }
    }
}

internal sealed class BillingException(int statusCode, string message, HttpStatusCode? providerStatus = null) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
    internal HttpStatusCode? ProviderStatus { get; } = providerStatus;

    internal static BillingException Unavailable(string message) => new(StatusCodes.Status503ServiceUnavailable, message);
    internal static BillingException InvalidResponse() => new(StatusCodes.Status502BadGateway, "Billing returned an unexpected response.");
}
