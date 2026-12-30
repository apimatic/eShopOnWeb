using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

    public static HttpClient NewClient => _application.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new System.Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = CreateApplication();
    }

    private static WebApplicationFactory<Program> CreateApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-only-api-key",
                    ["Maxio:Subdomain"] = "test-only-site",
                    ["Maxio:ProductFamilyHandle"] = "test-only-family",
                    ["MAXIO_ENVIRONMENT"] = "US"
                })));
}
