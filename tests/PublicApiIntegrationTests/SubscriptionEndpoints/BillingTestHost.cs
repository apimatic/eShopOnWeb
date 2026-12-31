using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The real PublicApi with only the network and the clock's reading replaced.</summary>
public sealed class BillingTestHost : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public BillingTestHost(Dictionary<string, string>? settings = null)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Maxio);
            });
            foreach (var (key, value) in settings ?? new())
            {
                builder.UseSetting(key, value);
            }
        });
        Client = _factory.CreateClient();
        // The in-memory database is shared by every host in the process, so each test gets its own shopper.
        SignInAs(UserName);
    }

    public FakeMaxio Maxio { get; } = new();
    public ShiftedClock Clock { get; } = new();
    public HttpClient Client { get; }
    public string UserName { get; } = $"jo.shopper.{Guid.NewGuid():N}@example.com";
    public string SubscriptionReference(string plan, int ordinal = 1) =>
        BillingReferences.ForSubscription(BillingReferences.ForCustomer(UserName), plan, ordinal);

    public void SignInAs(string userName) =>
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));

    public Task<HttpResponseMessage> SubscribeAsync(string? plan) =>
        Client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    public async Task<BillingClaimState?> GetClaimStateAsync(string reference)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IBillingClaimStore>().GetStateAsync(reference, CancellationToken.None);
    }

    public async Task SettleClaimsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISubscriptionService>().SettleClaimsAsync(CancellationToken.None);
    }

    public void Dispose() => _factory.Dispose();

    public sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Shift { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
    }
}
