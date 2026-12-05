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
    private static WebApplicationFactory<Program> _application = new();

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
        // The host refuses to start without the Mindbody settings; take them from the same environment
        // variables the sandbox credentials are provided in (user-secrets also work). Nothing is stored here.
        var settings = new Dictionary<string, string?>();
        foreach (var (key, variable) in new[]
        {
            ("Mindbody:ApiKey", "MINDBODY_API_KEY"), ("Mindbody:SiteId", "MINDBODY_SITE_ID"),
            ("Mindbody:Username", "MINDBODY_USERNAME"), ("Mindbody:Password", "MINDBODY_PASSWORD"),
        })
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) settings[key] = value;
        }

        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings)));
    }
}
