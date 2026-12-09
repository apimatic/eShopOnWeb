using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = NewApplication();

    // The host refuses to start without Mindbody settings. Tests never reach the studio: these are placeholders
    // (not real credentials) that satisfy the startup check and take precedence over any local user-secrets.
    private static WebApplicationFactory<Program> NewApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "test-api-key",
                ["Mindbody:SiteId"] = "-99",
                ["Mindbody:Username"] = "test-user",
                ["Mindbody:Password"] = "test-password",
                ["Mindbody:BaseUrl"] = "http://localhost:1",
            })));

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
        _application = NewApplication();

    }
}
