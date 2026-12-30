using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    /// <summary>The fake Maxio API every test host talks to (no network, no real credentials).</summary>
    public static FakeMaxio Maxio { get; } = new();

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
        Maxio.Reset();
        _application = CreateFactory(new Dictionary<string, string?>());
    }

    /// <summary>
    /// A test host whose Maxio settings are placeholders (overriding any developer user-secrets) and whose Maxio
    /// HttpClient is served by <see cref="Maxio"/>. <paramref name="overrides"/> replaces individual Maxio:* keys.
    /// </summary>
    public static WebApplicationFactory<Program> CreateFactory(IDictionary<string, string?> overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-placeholder-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = "eshop-subscribe",
            ["Maxio:BaseUrl"] = "https://maxio.test.invalid",
        };
        foreach (var (key, value) in overrides)
            settings[key] = value;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Maxio));
        });
    }
}
