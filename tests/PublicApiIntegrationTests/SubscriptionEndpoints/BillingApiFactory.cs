using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class BillingApiFactory : WebApplicationFactory<Program>
{
    private const string Password = "Integration-only1!";
    internal const string BaseUrl = "https://billing.example.invalid/override";
    internal const string Family = "test-memberships";
    internal const string ProviderKey = "fake-provider-key";
    internal MaxioStub Maxio { get; } = new();

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // Program reads the signing key before Build(), so pass it in via the host's startup arguments.
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [IdentityTokenSigningKey.ConfigurationKey] = "integration-tests-only-signing-key-not-a-secret",
            ["UseOnlyInMemoryDatabase"] = "true"
        }));
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:BaseUrl"] = BaseUrl,
            ["Maxio:Subdomain"] = "not a subdomain",
            ["Maxio:ApiKey"] = ProviderKey,
            ["Maxio:ProductFamilyHandle"] = Family
        }));
        builder.ConfigureTestServices(services =>
        {
            var root = new InMemoryDatabaseRoot();
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("BillingTestCatalog", root));
            services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("BillingTestIdentity", root));

            // Replace the transport after the app configures its typed client; never allow real outbound HTTP.
            services.PostConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = Maxio));
        });
    }

    internal HttpClient CreateApiClient(bool handleCookies = false) => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = handleCookies,
    });

    internal async Task<string> SignInAsync(HttpClient client, string userId, string email, bool expectCookie = false)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var created = await users.CreateAsync(new ApplicationUser { Id = userId, Email = email, UserName = email }, Password);
        Assert.IsTrue(created.Succeeded);

        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username = email, password = Password });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        if (expectCookie)
        {
            Assert.IsTrue(response.Headers.Contains("Set-Cookie"));
        }

        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Token));
        return result.Token!;
    }
}
