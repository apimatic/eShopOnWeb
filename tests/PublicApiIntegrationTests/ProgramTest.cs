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
    private static WebApplicationFactory<Program> _application = CreateApplication();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>A client of a host of its own: its in-memory records start empty, as after a restart.</summary>
    public static HttpClient NewIsolatedClient(string? baseUrl = null)
        => CreateApplication(baseUrl).CreateClient();

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = CreateApplication();
    }

    // The studio tests run against the Mindbody sandbox: its credentials come from the environment
    // variables of the machine (nothing is stored in the repository) and reach the app as the Mindbody: section.
    private static WebApplicationFactory<Program> CreateApplication(string? baseUrl = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = Environment.GetEnvironmentVariable("MINDBODY_API_KEY"),
                ["Mindbody:SiteId"] = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"),
                ["Mindbody:Username"] = Environment.GetEnvironmentVariable("MINDBODY_USERNAME"),
                ["Mindbody:Password"] = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"),
                ["Mindbody:BaseUrl"] = baseUrl,
            })));
}
