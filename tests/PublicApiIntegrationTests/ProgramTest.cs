using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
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

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }

    /// <summary>
    /// The host refuses to start without the Mindbody settings. Outside Development they come from the sandbox
    /// environment variables (names only here: the values are never written to the repository); in Development
    /// they come from the project's user-secrets.
    /// </summary>
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>();
                void Map(string key, string variable)
                {
                    var value = System.Environment.GetEnvironmentVariable(variable);
                    if (!string.IsNullOrWhiteSpace(value))
                        settings[key] = value;
                }
                Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
                Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
                Map("Mindbody:Username", "MINDBODY_USERNAME");
                Map("Mindbody:Password", "MINDBODY_PASSWORD");
                if (settings.Count > 0)
                    config.AddInMemoryCollection(settings);
            }));
}
