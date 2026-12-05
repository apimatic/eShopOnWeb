using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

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
        // The Mindbody sandbox credentials are taken from the environment (never from a file in the repository).
        var mindbody = new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = System.Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
            ["Mindbody:SiteId"] = System.Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
            ["Mindbody:Username"] = System.Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
            ["Mindbody:Password"] = System.Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
        };
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(mindbody)));
    }
}
