using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    /// <summary>True when the Mindbody sandbox credentials are in the environment (MINDBODY_API_KEY, MINDBODY_SITE_ID, MINDBODY_USERNAME, MINDBODY_PASSWORD).</summary>
    public static bool SandboxConfigured =>
        new[] { "MINDBODY_API_KEY", "MINDBODY_SITE_ID", "MINDBODY_USERNAME", "MINDBODY_PASSWORD" }
            .All(n => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(n)));

    // The host refuses to start without the Mindbody settings. Take them from the environment when present (sandbox runs);
    // otherwise use inert placeholders so the catalog tests, which never call Mindbody, can still start the host.
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, cfg) =>
        {
            string Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : "not-configured-for-tests";
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Env("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = SandboxConfigured ? Env("MINDBODY_SITE_ID") : "0",
                ["Mindbody:Username"] = Env("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Env("MINDBODY_PASSWORD"),
            });
        }));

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
        _application = Create();

    }
}
