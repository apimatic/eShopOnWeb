using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc.Testing;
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

    /// <summary>True when the Mindbody sandbox credentials are present in the environment.</summary>
    public static bool HasMindbodySandbox { get; private set; }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The sandbox credentials live in the MINDBODY_* environment variables; the app reads them as Mindbody:*.
        var map = new[] { ("ApiKey", "MINDBODY_API_KEY"), ("SiteId", "MINDBODY_SITE_ID"), ("Username", "MINDBODY_USERNAME"), ("Password", "MINDBODY_PASSWORD") };
        HasMindbodySandbox = map.All(m => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(m.Item2)));
        foreach (var (key, variable) in map)
        {
            if (HasMindbodySandbox)
            {
                Environment.SetEnvironmentVariable($"Mindbody__{key}", Environment.GetEnvironmentVariable(variable));
            }
            else
            {
                // The app refuses to start without the settings; these placeholders only let it start. They are not
                // credentials, and no test that calls Mindbody runs without the real ones.
                Environment.SetEnvironmentVariable($"Mindbody__{key}", key == "SiteId" ? "-99" : "not-configured");
            }
        }

        _application = new WebApplicationFactory<Program>();

    }
}
