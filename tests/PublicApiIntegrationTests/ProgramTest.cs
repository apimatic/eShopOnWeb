using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

    /// <summary>The Maxio sandbox credentials come from the MAXIO_* environment variables, never from a file.</summary>
    private static WebApplicationFactory<Program> CreateApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>();
            void Map(string key, string variable)
            {
                var value = System.Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) settings[key] = value;
            }
            Map("Maxio:ApiKey", "MAXIO_API_KEY");
            Map("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
            Map("Maxio:Environment", "MAXIO_ENVIRONMENT");
            config.AddInMemoryCollection(settings);
        }));

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    public static System.IServiceProvider Services => _application.Services;

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = CreateApplication();

    }
}
