using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using PublicApiIntegrationTests.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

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
        // Placeholder Maxio settings (no real values) so the host's fail-fast validation passes without
        // credentials; the .invalid host guarantees these tests can never reach a real Maxio site.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(SubscriptionApiFactory.PlaceholderMaxioSettings("https://maxio.invalid"))));

    }
}
