using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts PublicApi with the Maxio client pointed at a <see cref="FakeMaxioServer"/>. Every Maxio
/// setting is overridden here, so nothing from the developer's environment or user-secrets is used.
/// </summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = FakeMaxioServer.ApiKey,
        ["Maxio:Subdomain"] = "",
        ["Maxio:ProductFamilyHandle"] = FakeMaxioServer.ProductFamilyHandle,
        ["Maxio:BaseUrl"] = FakeMaxioServer.BaseUrl,
        ["Maxio:Environment"] = "",
        ["Maxio:PaymentCollectionMethod"] = "remittance",
        ["Maxio:PlanCacheSeconds"] = "60"
    };

    public SubscriptionApiFactory() : this(new FakeMaxioServer())
    {
    }

    /// <summary>Creates another app instance backed by an existing fake Maxio site.</summary>
    public SubscriptionApiFactory(FakeMaxioServer maxio)
    {
        Maxio = maxio;
    }

    public FakeMaxioServer Maxio { get; }

    public SubscriptionApiFactory WithSetting(string key, string? value)
    {
        _settings[key] = value;
        return this;
    }

    /// <summary>
    /// An anonymous client. It talks HTTPS so the app's HTTPS redirection never comes into play:
    /// a redirect would silently drop the Authorization header on the follow-up request.
    /// </summary>
    public HttpClient CreateApiClient()
        => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    public HttpClient CreateClientFor(string token)
    {
        var client = CreateApiClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_settings));

        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioBillingGateway.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}
