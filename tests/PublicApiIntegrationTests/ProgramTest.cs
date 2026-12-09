using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    /// <summary>
    /// The studio integration talks to the real Mindbody sandbox. Its settings come from the same
    /// environment variables that feed user-secrets locally; nothing is stored in the repository.
    /// </summary>
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>();
                void Map(string key, string variable)
                {
                    var value = Environment.GetEnvironmentVariable(variable);
                    if (!string.IsNullOrWhiteSpace(value)) settings[key] = value;
                }
                Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
                Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
                Map("Mindbody:Username", "MINDBODY_USERNAME");
                Map("Mindbody:Password", "MINDBODY_PASSWORD");
                config.AddInMemoryCollection(settings);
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
