using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    /// <summary>
    /// The host refuses to start without the Mindbody settings; the sandbox credentials come from the
    /// environment variables (never from a file in the repository).
    /// </summary>
    private static WebApplicationFactory<Program> Create() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>();
            void Map(string key, string variable)
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    settings[key] = value;
                }
            }

            Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
            Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
            Map("Mindbody:Username", "MINDBODY_USERNAME");
            Map("Mindbody:Password", "MINDBODY_PASSWORD");
            config.AddInMemoryCollection(settings);
        }));

    public static bool HasMindbodyCredentials =>
        new[] { "MINDBODY_API_KEY", "MINDBODY_SITE_ID", "MINDBODY_USERNAME", "MINDBODY_PASSWORD" }
            .All(v => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)));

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
