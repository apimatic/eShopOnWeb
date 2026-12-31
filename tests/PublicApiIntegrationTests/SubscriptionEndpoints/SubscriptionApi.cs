using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The PublicApi host wired to a <see cref="FakeMaxio"/>.
/// </summary>
public sealed class SubscriptionApi : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.Family,
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:BaseUrl"] = "http://maxio.test/base"
    };

    public SubscriptionApi(params (string Key, string? Value)[] overrides)
    {
        foreach (var (key, value) in overrides) _settings[key] = value;
    }

    public FakeMaxio Maxio { get; } = new();

    /// <summary>
    /// A client that speaks https from the start. An http request would be redirected whenever the
    /// machine configures an https port, and the redirect drops the Authorization header.
    /// </summary>
    public HttpClient CreateApiClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_settings));
        builder.ConfigureServices(services => services
            .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    /// <summary>Signs in a user nobody else uses, so tests do not share claims.</summary>
    public async Task<Shopper> NewShopperAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        var client = CreateApiClient();

        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            if (!created.Succeeded) throw new InvalidOperationException("Could not create the test user.");
        }

        var response = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return new Shopper(client, userName);
    }

    /// <summary>Makes a shopper's claim look as old as one left behind minutes ago.</summary>
    public async Task AgeSubscriptionClaimAsync(Shopper shopper, string planHandle)
    {
        using var scope = Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var key = $"subscription:eshop-user:{shopper.UserName}:{planHandle}";
        var claim = await context.SubscriptionClaims.SingleAsync(c => c.Key == key);
        context.Entry(claim).Property(c => c.UpdatedAt).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-5);
        await context.SaveChangesAsync();
    }
}

public sealed record Shopper(HttpClient Client, string UserName)
{
    public Task<HttpResponseMessage> SubscribeAsync(string? planHandle = "test-pro") =>
        Client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    public async Task<IReadOnlyList<JsonElement>> SubscriptionsAsync()
    {
        var body = await Client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        return body.GetProperty("subscriptions").EnumerateArray().ToList();
    }
}
