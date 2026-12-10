using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    static ProgramTest()
    {
        // The API refuses to start without its Mindbody: settings. The tests run against the Mindbody sandbox, whose
        // credentials are supplied through these environment variables (names only; never values in the repository).
        Map("MINDBODY_API_KEY", "Mindbody__ApiKey");
        Map("MINDBODY_SITE_ID", "Mindbody__SiteId");
        Map("MINDBODY_USERNAME", "Mindbody__Username");
        Map("MINDBODY_PASSWORD", "Mindbody__Password");

        static void Map(string from, string to)
        {
            var value = System.Environment.GetEnvironmentVariable(from);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
            {
                System.Environment.SetEnvironmentVariable(to, value);
            }
        }
    }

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
        _application = new WebApplicationFactory<Program>();

    }
}
