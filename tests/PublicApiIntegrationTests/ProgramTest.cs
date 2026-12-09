using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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

    /// <summary>True when the sandbox credentials are available, so tests of the studio can reach Mindbody.</summary>
    public static bool HasSandboxCredentials =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_USERNAME"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(MindbodySettings())));
    }

    /// <summary>
    /// The Mindbody settings come from the sandbox environment variables. Without them the host still has to
    /// start for the tests that do not touch the studio, so it gets inert placeholders (the studio tests are
    /// then skipped, never faked).
    /// </summary>
    private static Dictionary<string, string?> MindbodySettings()
    {
        string Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : "not-configured";
        return new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = Get("MINDBODY_API_KEY"),
            ["Mindbody:SiteId"] = Get("MINDBODY_SITE_ID"),
            ["Mindbody:Username"] = Get("MINDBODY_USERNAME"),
            ["Mindbody:Password"] = Get("MINDBODY_PASSWORD"),
        };
    }
}
