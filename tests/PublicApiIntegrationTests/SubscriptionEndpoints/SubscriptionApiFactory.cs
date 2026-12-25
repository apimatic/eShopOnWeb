using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private const string ShopperPassword = "Fake-Shopper1!";

    public FakeMaxioHandler Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UseOnlyInMemoryDatabase"] = "true",
            ["Maxio:ApiKey"] = FakeMaxioHandler.ApiKey,
            ["Maxio:Subdomain"] = "billing-test",
            ["Maxio:BaseUrl"] = FakeMaxioHandler.BaseUrl,
            ["Maxio:ProductFamilyHandle"] = FakeMaxioHandler.ProductFamilyHandle
        }));
        builder.ConfigureTestServices(services => services.AddHttpClient("Maxio")
            .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    public async Task<HttpClient> CreateShopperClientAsync()
    {
        var email = $"shopper-{Guid.NewGuid():N}@example.test";
        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email }, ShopperPassword);
            Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(error => error.Description)));
        }

        var client = CreateApiClient();
        try
        {
            using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = email, password = ShopperPassword });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
            Assert.IsNotNull(authentication);
            Assert.IsTrue(authentication.Result);
            Assert.IsFalse(string.IsNullOrWhiteSpace(authentication.Token));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
