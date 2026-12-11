using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A PublicApi host whose Maxio SDK client talks to <see cref="FakeMaxio"/> instead of the network,
/// plus a freshly created user (the in-memory identity store is shared across hosts in one test run).
/// </summary>
public sealed class SubscriptionTestHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    private SubscriptionTestHost(WebApplicationFactory<Program> factory, FakeMaxio maxio)
    {
        _factory = factory;
        Maxio = maxio;
    }

    public FakeMaxio Maxio { get; }

    public HttpClient Client { get; private set; } = default!;

    public string UserName { get; private set; } = default!;

    public static async Task<SubscriptionTestHost> StartAsync(FakeMaxio? maxio = null)
    {
        maxio ??= new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));

        var host = new SubscriptionTestHost(factory, maxio);
        host.UserName = $"subscriber-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = host.UserName, Email = host.UserName }, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("Could not create the test user.");
            }
        }

        host.Client = factory.CreateClient();
        host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(host.UserName));
        return host;
    }

    public HttpClient AnonymousClient() => _factory.CreateClient();

    public Task<HttpResponseMessage> SubscribeAsync(string? planHandle) =>
        Client.PostAsync("api/subscriptions", new StringContent(
            JsonSerializer.Serialize(new { planHandle, firstName = "Test", lastName = "Subscriber" }), Encoding.UTF8, "application/json"));

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
