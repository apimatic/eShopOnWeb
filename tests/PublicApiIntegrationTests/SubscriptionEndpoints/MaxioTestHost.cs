using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A PublicApi test host with the Maxio SDK's named HttpClient stubbed out.
/// Tests talk HTTPS directly to the host (no redirect hop, so the Authorization header
/// survives) and obtain bearer tokens through the app's own /api/authenticate endpoint —
/// the same path a real client uses. Each test gets its own Identity user, so per-user
/// subscription claims never collide between tests regardless of store sharing.
/// </summary>
public sealed class MaxioTestHost : IDisposable
{
    public const string TestPassword = "Pass@word1";

    private readonly WebApplicationFactory<Program> _factory;

    public MaxioTestHost(MaxioStubHandler stub)
    {
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    // Chain the stub onto the SDK's own named client (registered by
                    // AddMaxioAdvancedBillingClient) — per dotnet-testing's DI seam.
                    services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => stub);
                });
            });

        Client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    public HttpClient Client { get; }

    public async Task EnsureTestUserAsync(string username)
    {
        using var scope = _factory.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (await userManager.FindByNameAsync(username) is null)
        {
            var result = await userManager.CreateAsync(
                new ApplicationUser { UserName = username, Email = username }, TestPassword);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Could not create test user: {string.Join("; ", result.Errors.Select(e => e.Description))}");
            }
        }
    }

    public async Task<string> AuthenticateAsync(string username)
    {
        var json = JsonSerializer.Serialize(new { username, password = TestPassword });
        var response = await Client.PostAsync("api/authenticate",
            new StringContent(json, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    public HttpRequestMessage Get(string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    public HttpRequestMessage Post(string path, string json, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    public void Dispose() => _factory.Dispose();
}