using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

    /// <summary>
    /// The Mindbody sandbox settings come from the MINDBODY_* environment variables (their names only are written here);
    /// the app refuses to start without them, as it does in production.
    /// </summary>
    private static WebApplicationFactory<Program> CreateApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = System.Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = System.Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = System.Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = System.Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
            })));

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
}
