using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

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
        _application = CreateApplication();
    }

    /// <summary>
    /// The studio integration refuses to start without Mindbody settings. The sandbox credentials come from the
    /// MINDBODY_* environment variables (never from a file in the repository); when they are not set, a clearly
    /// fake value lets the host start and only the tests that really call Mindbody are skipped.
    /// </summary>
    private static WebApplicationFactory<Program> CreateApplication()
    {
        string Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : "not-configured";
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Env("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = Env("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = Env("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Env("MINDBODY_PASSWORD"),
            })));
    }

    public static bool SandboxConfigured =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"))
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"))
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MINDBODY_USERNAME"))
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));
}
