using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi as it really runs, with only the network to Maxio replaced.</summary>
public class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    public SubscriptionTimings Timings { get; init; } = new() { InFlightPollInterval = TimeSpan.FromMilliseconds(20) };

    public Dictionary<string, string?> Settings { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(Settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
            services.AddSingleton(Timings);
        });
    }

    /// <summary>A client signed in as a new user, so tests do not share billing state.</summary>
    public async Task<(HttpClient Client, string UserName)> NewShopperAsync()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var userName = $"Shopper.{Guid.NewGuid():N}@example.com";

        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
        }

        await SignInAsync(client, userName);
        return (client, userName);
    }

    public static async Task SignInAsync(HttpClient client, string userName)
    {
        var response = await client.PostAsJsonAsync("api/authenticate",
            new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }
}
