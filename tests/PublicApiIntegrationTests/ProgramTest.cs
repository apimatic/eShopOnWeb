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
    /// The host refuses to start without the Mindbody settings. The sandbox credentials are handed to it from the
    /// environment variables they are provisioned in (or from user-secrets) at run time; none is stored in the repo.
    /// </summary>
    public static WebApplicationFactory<Program> Create(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var fromEnvironment = new Dictionary<string, string?>();
                void Map(string key, string variable)
                {
                    var value = Environment.GetEnvironmentVariable(variable);
                    if (!string.IsNullOrWhiteSpace(value)) fromEnvironment[$"Mindbody:{key}"] = value;
                }
                Map("ApiKey", "MINDBODY_API_KEY");
                Map("SiteId", "MINDBODY_SITE_ID");
                Map("Username", "MINDBODY_USERNAME");
                Map("Password", "MINDBODY_PASSWORD");
                Map("BaseUrl", "MINDBODY_BASE_URL");
                config.AddInMemoryCollection(fromEnvironment);
            });
            configure?.Invoke(builder);
        });
}
