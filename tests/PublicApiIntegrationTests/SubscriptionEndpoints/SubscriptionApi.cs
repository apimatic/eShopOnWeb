using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi wired to a <see cref="FakeMaxio"/>, with a signed-in shopper of its own.</summary>
public sealed class SubscriptionApi : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    private SubscriptionApi(FakeMaxio maxio, SubscriptionTimings timings)
    {
        Maxio = maxio;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddSingleton(timings);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => maxio);
        }));
        UserName = $"Shopper-{Guid.NewGuid():N}@example.com";
    }

    public FakeMaxio Maxio { get; }
    public string UserName { get; }
    public string CustomerReference => UserName.ToLowerInvariant();
    public HttpClient Client { get; private set; } = null!;
    public IServiceProvider Services => _factory.Services;

    public static async Task<SubscriptionApi> StartAsync(FakeMaxio? maxio = null, TimeSpan? claimLease = null)
    {
        var api = new SubscriptionApi(maxio ?? new FakeMaxio(), new SubscriptionTimings
        {
            SettleDelay = TimeSpan.FromMilliseconds(10),
            ClaimWait = TimeSpan.FromSeconds(5),
            ClaimPollInterval = TimeSpan.FromMilliseconds(20),
            ClaimLease = claimLease ?? TimeSpan.FromMinutes(2)
        });

        using var scope = api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var created = await users.CreateAsync(new ApplicationUser { UserName = api.UserName, Email = api.UserName });
        Assert.IsTrue(created.Succeeded);

        api.Client = api.ClientFor(api.UserName);
        return api;
    }

    public HttpClient ClientFor(string? userName)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            // Otherwise the redirect to https, where configured, drops the bearer token.
            BaseAddress = new Uri("https://localhost")
        });
        if (userName is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        }
        return client;
    }

    public Task<HttpResponseMessage> SubscribeAsync(string? planHandle) =>
        Client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    public void Dispose() => _factory.Dispose();
}
