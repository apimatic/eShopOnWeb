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

    private static void MapSandboxSetting(string from, string to)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(to)))
            System.Environment.SetEnvironmentVariable(to, System.Environment.GetEnvironmentVariable(from));
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The studio endpoints talk to the Mindbody sandbox. The host refuses to start without its settings,
        // so hand it the sandbox credentials the environment already holds (never written to a file).
        MapSandboxSetting("MINDBODY_API_KEY", "Mindbody__ApiKey");
        MapSandboxSetting("MINDBODY_SITE_ID", "Mindbody__SiteId");
        MapSandboxSetting("MINDBODY_USERNAME", "Mindbody__Username");
        MapSandboxSetting("MINDBODY_PASSWORD", "Mindbody__Password");

        _application = new WebApplicationFactory<Program>();

    }
}
