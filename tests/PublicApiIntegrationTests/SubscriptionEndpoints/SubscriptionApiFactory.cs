using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Boots the real PublicApi with (1) placeholder Maxio settings, (2) <see cref="MaxioStub"/> as the transport
/// under the real Maxio SDK client and (3) its own in-memory catalog database, so claims never leak between tests.
/// </summary>
public class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public const string TestApiKey = "test-api-key";
    public const string TestBaseUrl = "https://maxio.test/billing";
    public const string TestProductFamily = "test-family";

    public MaxioStub Maxio { get; } = new();

    /// <summary>The Maxio configuration section for this host. All four keys are set explicitly so nothing on the machine (user-secrets, environment) leaks in.</summary>
    public Dictionary<string, string?> MaxioSettings { get; } = new()
    {
        ["Maxio:ApiKey"] = TestApiKey,
        ["Maxio:Subdomain"] = "",
        ["Maxio:ProductFamilyHandle"] = TestProductFamily,
        ["Maxio:BaseUrl"] = TestBaseUrl,
    };

    public SubscriptionServiceSettings ServiceSettings { get; set; } = new()
    {
        RequestBudget = TimeSpan.FromSeconds(20),
        ReconcileBudget = TimeSpan.FromSeconds(2),
        ClaimAbandonedAfter = TimeSpan.FromSeconds(45),
        SettlementWait = TimeSpan.FromSeconds(8),
        SettlementPollInterval = TimeSpan.FromMilliseconds(20),
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(MaxioSettings));

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);

            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.AddSingleton(new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase("Catalog-" + Guid.NewGuid())
                .Options);

            services.RemoveAll<SubscriptionServiceSettings>();
            services.AddSingleton(ServiceSettings);
        });
    }

    /// <summary>A client that talks HTTPS (so UseHttpsRedirection never redirects and drops the bearer token).</summary>
    public HttpClient CreateApiClient(string? bearerToken)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (bearerToken is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client;
    }

    public HttpClient CreateShopperClient() => CreateApiClient(ApiTokenHelper.GetNormalUserToken());
}
