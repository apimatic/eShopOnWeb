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
    private static WebApplicationFactory<Program> _application = Create();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>True when the Mindbody sandbox credentials are present in the environment (they are never written to a file).</summary>
    public static bool HasSandbox =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_USERNAME")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));

    /// <summary>
    /// The host refuses to start without Mindbody settings. Sandbox values come from the MINDBODY_* environment variables;
    /// without them an inert placeholder lets the tests that never reach Mindbody run.
    /// </summary>
    public static WebApplicationFactory<Program> Create(Dictionary<string, string?>? mindbody = null)
    {
        var settings = mindbody ?? new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY") ?? "not-configured",
            ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID") ?? "not-configured",
            ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME") ?? "not-configured",
            ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD") ?? "not-configured",
        };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings)));
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }
}
