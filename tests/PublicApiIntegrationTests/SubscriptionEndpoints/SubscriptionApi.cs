using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi talking to a <see cref="FakeMaxio"/>, with a database of its own.</summary>
public sealed class SubscriptionApi : WebApplicationFactory<Program>
{
    public const string SHOPPER = "demouser@microsoft.com";

    private readonly FakeMaxio _maxio;
    private readonly Dictionary<string, string?> _settings;
    private readonly string _databaseName = Guid.NewGuid().ToString();

    public SubscriptionApi(FakeMaxio maxio, Dictionary<string, string?>? settings = null)
    {
        _maxio = maxio;
        _settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = FakeMaxio.FAMILY,
            ["Maxio:BaseUrl"] = ""
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            _settings[key] = value;
        }
    }

    public AdjustableClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddSingleton<TimeProvider>(Clock);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio);
        });
    }

    public HttpClient CreateClientFor(string? userName)
    {
        // https, because following the redirect from http drops the Authorization header.
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (userName != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        }

        return client;
    }

    public Task<HttpResponseMessage> SubscribeAsync(string planHandle, string userName = SHOPPER)
        => CreateClientFor(userName).PostAsync("api/subscriptions",
            new StringContent($$"""{ "planHandle": "{{planHandle}}" }""", Encoding.UTF8, "application/json"));

    public Task<HttpResponseMessage> GetMySubscriptionsAsync(string userName = SHOPPER)
        => CreateClientFor(userName).GetAsync("api/my-subscriptions");

    public sealed class AdjustableClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }
}
