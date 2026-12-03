using System;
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
    private static WebApplicationFactory<Program> _application = Create();

    public static WebApplicationFactory<Program> Application => _application;

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>True when the sandbox settings are available (from the MINDBODY_* environment variables).</summary>
    public static bool HasStudioSandbox =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_USERNAME"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }

    // The app refuses to start without Mindbody settings. The sandbox credentials come from the environment when present
    // (never from a file in the repository); otherwise inert placeholders let the non-studio tests run offline.
    private static WebApplicationFactory<Program> Create() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY") ?? "offline-placeholder",
            ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID") ?? "-99",
            ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME") ?? "offline-placeholder",
            ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD") ?? "offline-placeholder",
        })));
}
