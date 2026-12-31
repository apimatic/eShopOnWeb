using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// PublicApi wired to a <see cref="FakeMaxio"/>
/// </summary>
public class SubscriptionApi : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    /// <summary>Set explicitly so that a developer's real Maxio user-secrets are never picked up.</summary>
    public Dictionary<string, string?> Settings { get; } = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = ""
    };

    public SubscriptionApi()
    {
        // Over plain http, HTTPS redirection can kick in and the redirected request loses its token.
        ClientOptions.BaseAddress = new Uri("https://localhost");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(Settings));
        builder.ConfigureTestServices(services =>
            services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    public HttpClient CreateClientFor(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public HttpClient CreateShopperClient() => CreateClientFor(ApiTokenHelper.GetNormalUserToken());

    public static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });
}
