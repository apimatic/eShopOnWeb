using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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
    /// The host refuses to start without Maxio settings. The sandbox credentials come from the environment
    /// variables MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN and MAXIO_ENVIRONMENT when they are set (otherwise from
    /// user-secrets); nothing is stored in the repository.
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
                Map("Maxio:ApiKey", "MAXIO_API_KEY");
                Map("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
                Map("Maxio:Environment", "MAXIO_ENVIRONMENT");
                config.AddInMemoryCollection(settings);
            }));
}
