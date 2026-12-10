using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    /// <summary>
    /// The host refuses to start without the Mindbody settings. They come from the MINDBODY_* environment variables
    /// (the sandbox); when those are absent a placeholder keeps the host starting for the tests that never reach Mindbody.
    /// </summary>
    public static bool HasSandbox => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"));

    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
        {
            string Pick(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } v ? v : "placeholder";
            config.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Pick("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = Pick("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = Pick("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Pick("MINDBODY_PASSWORD"),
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
