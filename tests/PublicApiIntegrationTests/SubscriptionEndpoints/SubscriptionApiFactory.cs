using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Boots the real PublicApi with the real Maxio SDK client and gateway, a fake Maxio behind the SDK's
/// HttpClient, and a claim database of its own. Each test creates one, so no state is shared.
/// </summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-api-key-not-a-secret";
    public const string BaseUrl = "https://maxio.invalid";

    private readonly string _databaseName = "SubscriptionTests-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = ApiKey,
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle,
        ["Maxio:BaseUrl"] = BaseUrl,
        // Whatever the developer's user-secrets hold, tests never use them.
        ["Maxio:Subdomain"] = "ignored-because-base-url-is-set"
    };

    public SubscriptionApiFactory(FakeMaxio? maxio = null)
    {
        Maxio = maxio ?? new FakeMaxio();
    }

    public FakeMaxio Maxio { get; }

    public SubscriptionServiceOptions ServiceOptions { get; set; } = new()
    {
        DuplicateWait = TimeSpan.FromSeconds(10),
        DuplicatePollInterval = TimeSpan.FromMilliseconds(20)
    };

    public SubscriptionApiFactory WithSetting(string key, string? value)
    {
        _settings[key] = value;
        return this;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));

        builder.ConfigureServices(services =>
        {
            services.AddScoped(sp => new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase(_databaseName)
                .UseApplicationServiceProvider(sp)
                .Options);

            services.AddSingleton(ServiceOptions);

            // The SDK's own named client: only its transport is replaced.
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }

    /// <summary>
    /// An HTTPS base address keeps UseHttpsRedirection from answering with a redirect, which would make
    /// HttpClient drop the Authorization header.
    /// </summary>
    public HttpClient CreateApiClient(string? bearerToken)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (bearerToken is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return client;
    }
}
