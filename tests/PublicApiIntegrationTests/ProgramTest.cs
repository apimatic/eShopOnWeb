using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net.Http;

namespace PublicApiIntegrationTests;

/// <summary>
/// Hosts the PublicApi for tests. The Mindbody sandbox credentials come from the environment variables
/// MINDBODY_API_KEY, MINDBODY_SITE_ID, MINDBODY_USERNAME and MINDBODY_PASSWORD and are handed to the host
/// as the Mindbody: configuration section (nothing is written to a file).
/// </summary>
public class PublicApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>();
            void Map(string key, string variable)
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value))
                    settings[key] = value;
            }

            Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
            Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
            Map("Mindbody:Username", "MINDBODY_USERNAME");
            Map("Mindbody:Password", "MINDBODY_PASSWORD");
            config.AddInMemoryCollection(settings);
        });
    }
}

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new PublicApiFactory();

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
        _application = new PublicApiFactory();

    }
}
