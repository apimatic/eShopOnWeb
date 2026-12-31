using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi with a <see cref="FakeMaxio"/> behind it, called as one shopper of its own.</summary>
public sealed class SubscriptionApi : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public SubscriptionApi(BillingTimings? timings = null)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
            services.Replace(ServiceDescriptor.Singleton(timings ?? new BillingTimings()));
        }));

        Client = CreateClient(UserName);
    }

    public FakeMaxio Maxio { get; } = new();

    // The in-memory database is shared by all hosts of the test run, so every test needs a new shopper.
    public string UserName { get; } = $"shopper-{Guid.NewGuid():N}@example.com";

    public HttpClient Client { get; }

    public IServiceProvider Services => _factory.Services;

    public HttpClient CreateClient(string? userName)
    {
        // https, because the API redirects plain http and a redirect drops the token.
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (userName is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        }

        return client;
    }

    public Task<HttpResponseMessage> SubscribeAsync(string? planHandle) =>
        Client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    public List<BillingClaim> Claims()
    {
        using var scope = Services.CreateScope();
        var customer = BillingReferences.ForCustomer(UserName);
        var plans = new[] { "gold", "silver" }
            .Select(p => BillingReferences.ForNextSubscription(UserName, p, Array.Empty<CustomerSubscription>())[..^1]).ToList();

        return scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims.AsEnumerable()
            .Where(c => c.Reference == customer || plans.Any(c.Reference.StartsWith))
            .ToList();
    }

    public void Dispose() => _factory.Dispose();
}
