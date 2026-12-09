using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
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
        // The studio features call the real Mindbody sandbox. Its settings come from the environment variables that carry the
        // sandbox credentials (never from a file in the repository), under the Mindbody: keys the app reads.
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
