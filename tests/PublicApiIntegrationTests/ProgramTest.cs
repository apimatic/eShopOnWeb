using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    /// <summary>
    /// Non-secret Maxio settings so the host's startup validation passes on any machine. The base URL points at a
    /// reserved, unroutable host: these tests never reach a real Maxio site (and never use a developer's user-secrets).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string?> TestMaxioSettings = new Dictionary<string, string?>
    {
        ["Maxio:ApiKey"] = "test-api-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "https://maxio.test",
    };

    private static WebApplicationFactory<Program> _application = CreateFactory();

    public static WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(TestMaxioSettings)));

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
        _application = CreateFactory();

    }
}
