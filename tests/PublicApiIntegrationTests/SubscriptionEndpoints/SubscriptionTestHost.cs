using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A PublicApi host whose Maxio SDK client talks to <see cref="FakeMaxio"/> instead of the network,
/// plus a freshly created shopper (claims and Maxio references are per user, so tests stay independent).
/// </summary>
public sealed class SubscriptionTestHost : IAsyncDisposable
{
    private SubscriptionTestHost(WebApplicationFactory<Program> factory, FakeMaxio maxio, string userName)
    {
        Factory = factory;
        Maxio = maxio;
        UserName = userName;
    }

    public WebApplicationFactory<Program> Factory { get; }
    public FakeMaxio Maxio { get; }
    public string UserName { get; }

    public static async Task<SubscriptionTestHost> StartAsync(FakeMaxio? maxio = null)
    {
        maxio ??= new FakeMaxio();
        var fake = maxio;
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake)));

        var userName = $"shopper-{Guid.NewGuid():N}@example.test";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
            Assert.IsTrue(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
        }

        return new SubscriptionTestHost(factory, maxio, userName);
    }

    public HttpClient CreateAuthenticatedClient()
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(UserName));
        return client;
    }

    public string CustomerReference => BillingIdentity.CustomerReferenceFor(UserName);

    public BillingClaimReconciler Reconciler =>
        Factory.Services.GetServices<IHostedService>().OfType<BillingClaimReconciler>().Single();

    public ValueTask DisposeAsync() => Factory.DisposeAsync();
}
