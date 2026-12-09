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
    private static WebApplicationFactory<Program> _application = null!;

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
        // The app refuses to start without its Mindbody settings. The sandbox credentials are read from the environment
        // at run time and are never stored in the repository.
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
