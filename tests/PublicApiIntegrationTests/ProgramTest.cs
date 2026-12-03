using System;
using System.Collections.Generic;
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

    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(MindbodySandboxSettings())));

    /// <summary>
    /// The host refuses to start without the Mindbody settings. The tests take the sandbox credentials from
    /// the environment variables the sandbox is provisioned with; nothing is stored in the repository.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string?>> MindbodySandboxSettings()
    {
        var map = new Dictionary<string, string>
        {
            ["Mindbody:ApiKey"] = "MINDBODY_API_KEY",
            ["Mindbody:SiteId"] = "MINDBODY_SITE_ID",
            ["Mindbody:Username"] = "MINDBODY_USERNAME",
            ["Mindbody:Password"] = "MINDBODY_PASSWORD",
            ["Mindbody:BaseUrl"] = "MINDBODY_BASE_URL",
        };
        foreach (var (key, variable) in map)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) yield return new KeyValuePair<string, string?>(key, value);
        }
    }
}
