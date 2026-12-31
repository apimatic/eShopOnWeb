using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Moves "now" forward without waiting; timers still run in real time.</summary>
public sealed class ShiftedClock : TimeProvider
{
    public TimeSpan Shift { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
}

/// <summary>PublicApi with Maxio replaced by <see cref="FakeMaxio"/>.</summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<CreateSubscriptionEndpoint>
{
    private readonly Dictionary<string, string?> _settings;

    public SubscriptionApiFactory(Dictionary<string, string?>? settings = null)
    {
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public FakeMaxio Maxio { get; } = new();

    public ShiftedClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
            services.AddSingleton<TimeProvider>(Clock);
        });
    }

    /// <summary>A client signed in as <paramref name="userName"/>. Tests use a fresh name so they don't share state.</summary>
    public HttpClient ClientFor(string userName)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature)
        };
        var handler = new JwtSecurityTokenHandler();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", handler.WriteToken(handler.CreateToken(descriptor)));
        return client;
    }
}
