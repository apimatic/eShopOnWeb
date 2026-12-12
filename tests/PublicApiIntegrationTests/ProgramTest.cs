using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PublicApiIntegrationTests.SubscriptionEndpoints;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateFactory();

    /// <summary>The fake Maxio every test host talks to (no network, no credentials).</summary>
    public static FakeMaxioHandler Maxio { get; private set; } = new();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        Maxio = new FakeMaxioHandler();
        _application = CreateFactory();
    }

    private static WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Placeholder, non-secret settings so the host's start-up validation passes and nothing
            // from the developer's user-secrets or environment is used by tests.
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "integration-test-key",
                ["Maxio:Subdomain"] = "integration-test",
                ["Maxio:ProductFamilyHandle"] = "integration-test-family",
                ["Maxio:BaseUrl"] = "https://maxio.integration-test.invalid",
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Maxio));
        });
}
