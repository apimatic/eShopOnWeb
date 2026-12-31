using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The real PublicApi, with only the network to Maxio replaced.
/// </summary>
public sealed class BillingApi : WebApplicationFactory<Program>
{
    private readonly BillingTimings _timings;
    private readonly Dictionary<string, string?> _settings;

    public BillingApi(BillingTimings? timings = null, Dictionary<string, string?>? settings = null)
    {
        _timings = timings ?? new BillingTimings();
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(_timings);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }

    public static string NewUser() => $"shopper-{Guid.NewGuid():N}@example.com";

    public HttpClient ClientFor(string? userName)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (userName != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(userName));
        }
        return client;
    }

    public Task<HttpResponseMessage> SubscribeAsync(string userName, string? planHandle) =>
        ClientFor(userName).PostAsJsonAsync("api/subscriptions", new { planHandle });

    public async Task SweepAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BillingClaimSweeper>().SweepAsync(CancellationToken.None);
    }

    private static string TokenFor(string userName)
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)), SecurityAlgorithms.HmacSha256Signature)
        }));
    }
}
