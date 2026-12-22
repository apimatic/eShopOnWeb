using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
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
        // The host refuses to start when the Maxio configuration is incomplete (fail-fast on the
        // billing capability). These are non-secret placeholders — not real credentials, which never
        // live in the repo — that satisfy the startup check for tests that never call Maxio.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-placeholder-not-a-credential",
                    ["Maxio:Subdomain"] = "test-placeholder-site",
                    ["Maxio:ProductFamilyHandle"] = "test-placeholder-family",
                    ["Maxio:Environment"] = "Us",
                });
            }));
    }
}
