using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static readonly WebApplicationFactory<Program> _application = CreateApplication();

    public static HttpClient NewClient => _application.CreateClient();

    internal static WebApplicationFactory<Program> CreateApplication(HttpMessageHandler? handler = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var identityDatabase = Guid.NewGuid().ToString();
            services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                .UseInMemoryDatabase(identityDatabase).Options);
            services.PostConfigure<MaxioSettings>(settings =>
            {
                settings.ApiKey = "test-only";
                settings.Subdomain = "test-shop";
                settings.ProductFamilyHandle = "membership";
                settings.BaseUrl = "https://billing.invalid/gateway";
            });
            if (handler != null)
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
        }));
}
