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
        // The host refuses to start without Mindbody settings; the sandbox credentials come from the
        // environment (never from a file in the repository).
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
            })));
    }
}
