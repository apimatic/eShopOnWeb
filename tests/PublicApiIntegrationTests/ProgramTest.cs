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
        // The studio endpoints talk to the real Mindbody sandbox: the Mindbody: settings come from the sandbox
        // environment variables (their values are never written to the repository).
        MapEnvironment("MINDBODY_API_KEY", "Mindbody__ApiKey");
        MapEnvironment("MINDBODY_SITE_ID", "Mindbody__SiteId");
        MapEnvironment("MINDBODY_USERNAME", "Mindbody__Username");
        MapEnvironment("MINDBODY_PASSWORD", "Mindbody__Password");
        _application = new WebApplicationFactory<Program>();
    }

    private static void MapEnvironment(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
        {
            System.Environment.SetEnvironmentVariable(to, value);
        }
    }
}
