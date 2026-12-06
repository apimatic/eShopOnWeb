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

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The app reads its Mindbody settings from the "Mindbody:" configuration section; the sandbox
        // credentials of the test machine are in these environment variables (names only, no values here).
        Map("MINDBODY_API_KEY", "Mindbody__ApiKey");
        Map("MINDBODY_SITE_ID", "Mindbody__SiteId");
        Map("MINDBODY_USERNAME", "Mindbody__Username");
        Map("MINDBODY_PASSWORD", "Mindbody__Password");
        _application = new WebApplicationFactory<Program>();

    }

    private static void Map(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
            System.Environment.SetEnvironmentVariable(to, value);
    }
}
