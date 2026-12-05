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

    /// <summary>
    /// The Mindbody sandbox settings come from the MINDBODY_* environment variables (never from a file in the
    /// repository); the app binds them from its Mindbody: configuration section.
    /// </summary>
    private static WebApplicationFactory<Program> Create()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var values = new Dictionary<string, string?>();
                void Map(string key, string env)
                {
                    var v = Environment.GetEnvironmentVariable(env);
                    if (!string.IsNullOrWhiteSpace(v)) values[key] = v;
                }
                Map("Mindbody:ApiKey", "MINDBODY_API_KEY");
                Map("Mindbody:SiteId", "MINDBODY_SITE_ID");
                Map("Mindbody:Username", "MINDBODY_USERNAME");
                Map("Mindbody:Password", "MINDBODY_PASSWORD");
                config.AddInMemoryCollection(values);
            }));

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }
}
