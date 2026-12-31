using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi hosted in memory with <see cref="FakeMaxio"/> behind the SDK.</summary>
public sealed class BillingApi : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public BillingApi(Dictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-api-key",
            ["Maxio:ProductFamilyHandle"] = "test-family",
            ["Maxio:BaseUrl"] = "http://maxio.invalid"
        };
        foreach (var setting in settings ?? new())
        {
            values[setting.Key] = setting.Value;
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioBillingServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Maxio));
        });
    }

    public FakeMaxio Maxio { get; } = new();

    public IServiceProvider Services => _factory.Services;

    // HTTPS, so that HTTPS redirection never drops the bearer token.
    public HttpClient AnonymousClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost")
    });

    /// <summary>A client signed in as a new user, so tests do not share claims.</summary>
    public async Task<HttpClient> NewShopperAsync()
    {
        var client = AnonymousClient();
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name },
            AuthorizationConstants.DEFAULT_PASSWORD);
        Assert.IsTrue(created.Succeeded);

        var token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(name);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json"));

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    public void Dispose() => _factory.Dispose();
}
