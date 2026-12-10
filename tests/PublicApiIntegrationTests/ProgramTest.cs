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

    /// <summary>True when the Mindbody sandbox credentials are in the environment (the studio tests that call Mindbody need them).</summary>
    public static bool HasSandbox =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_USERNAME"))
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
            {
                // The sandbox credentials come from the environment, never from a file. Without them the host
                // still has to start for the tests that never reach Mindbody, so those get a placeholder.
                var settings = new Dictionary<string, string?>();
                Map(settings, "Mindbody:ApiKey", "MINDBODY_API_KEY");
                Map(settings, "Mindbody:SiteId", "MINDBODY_SITE_ID");
                Map(settings, "Mindbody:Username", "MINDBODY_USERNAME");
                Map(settings, "Mindbody:Password", "MINDBODY_PASSWORD");
                config.AddInMemoryCollection(settings);
            }));
    }

    private static void Map(Dictionary<string, string?> settings, string key, string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        settings[key] = string.IsNullOrWhiteSpace(value) ? "not-configured" : value;
    }
}
