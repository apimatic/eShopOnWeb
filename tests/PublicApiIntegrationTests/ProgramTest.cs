using System.Collections.Generic;
using System.Net.Http;
using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PublicApiIntegrationTests.Subscriptions;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();
    public static StubMaxioHandler MaxioHandler { get; } = new();

    public static HttpClient NewClient => _application.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost")
    });

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = CreateApplication();
    }

    private static WebApplicationFactory<Program> CreateApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MAXIO_ENVIRONMENT"] = "US",
                    ["Maxio:ApiKey"] = "sdk-stub-test-key",
                    ["Maxio:Subdomain"] = "sdk-stub-site",
                    ["Maxio:ProductFamilyHandle"] = "sdk-stub-family",
                    ["Maxio:BaseUrl"] = "http://maxio-stub.test"
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("MaxioAdvancedBillingClient")
                    .ConfigurePrimaryHttpMessageHandler(() => MaxioHandler);
            });
        });
}
