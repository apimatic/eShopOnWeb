using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = NewFactory();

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
        _application = NewFactory();
    }

    /// <summary>
    /// The host refuses to start without its Mindbody settings. The sandbox credentials come from the environment
    /// (MINDBODY_*), or from user-secrets when those are not set; nothing is stored in the repository.
    /// </summary>
    public static WebApplicationFactory<Program> NewFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var fromEnvironment = new Dictionary<string, string?>();
            void Map(string key, string variable)
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) fromEnvironment[key] = value;
            }
            Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
            Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
            Map("Mindbody:Username", "MINDBODY_USERNAME");
            Map("Mindbody:Password", "MINDBODY_PASSWORD");
            if (fromEnvironment.Count > 0) config.AddInMemoryCollection(fromEnvironment);
        }));
}
