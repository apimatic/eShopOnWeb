using System;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Runs PublicApi against a <see cref="FakeMaxio"/>, whatever Maxio settings the machine has.</summary>
public class SubscriptionApplication : WebApplicationFactory<Program>
{
    private readonly FakeMaxio _maxio;
    private readonly Action<MaxioSettings>? _configure;

    public SubscriptionApplication(FakeMaxio maxio, Action<MaxioSettings>? configure = null)
    {
        _maxio = maxio;
        _configure = configure;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioSettings>(settings =>
            {
                settings.ApiKey = "test-key";
                settings.Subdomain = "test-site";
                settings.ProductFamilyHandle = FakeMaxio.FamilyHandle;
                settings.BaseUrl = null;
                _configure?.Invoke(settings);
            });
            services.AddHttpClient(nameof(IBillingGateway))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)
                .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);
        });
    }

    public HttpClient CreateClient(string? token)
    {
        // HTTPS avoids the redirect that would drop the Authorization header.
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }
}
