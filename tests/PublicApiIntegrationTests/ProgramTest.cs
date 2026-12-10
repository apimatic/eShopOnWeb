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
        // The host refuses to start without Mindbody settings: map the sandbox credentials from the environment
        // (nothing is stored in the repository).
        foreach (var (variable, key) in new[]
        {
            ("MINDBODY_API_KEY", "Mindbody__ApiKey"), ("MINDBODY_SITE_ID", "Mindbody__SiteId"),
            ("MINDBODY_USERNAME", "Mindbody__Username"), ("MINDBODY_PASSWORD", "Mindbody__Password"),
        })
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(key)))
                System.Environment.SetEnvironmentVariable(key, value);
        }

        _application = new WebApplicationFactory<Program>();

    }
}
