using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    public static WebApplicationFactory<Program> Application => _application;

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>
    /// The host refuses to start without Mindbody settings. Tests run against the Mindbody sandbox: the
    /// credentials come from the environment (the MINDBODY_* variables) and are handed to the app as its
    /// own Mindbody: settings. No value is written anywhere.
    /// </summary>
    public static void ConfigureMindbodyFromEnvironment()
    {
        foreach (var (setting, variable) in new[]
        {
            ("ApiKey", "MINDBODY_API_KEY"), ("SiteId", "MINDBODY_SITE_ID"),
            ("Username", "MINDBODY_USERNAME"), ("Password", "MINDBODY_PASSWORD"),
        })
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
                System.Environment.SetEnvironmentVariable($"Mindbody__{setting}", value);
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        ConfigureMindbodyFromEnvironment();
        _application = new WebApplicationFactory<Program>();

    }
}
