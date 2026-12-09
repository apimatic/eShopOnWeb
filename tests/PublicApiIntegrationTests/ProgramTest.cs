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

    public static System.IServiceProvider Services => _application.Services;

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The Mindbody sandbox credentials come from the environment (never from a file in the repo).
        // Configuration keys use the "Mindbody:" section; the environment form of that key uses "__".
        foreach (var (variable, key) in new[]
        {
            ("MINDBODY_API_KEY", "Mindbody__ApiKey"), ("MINDBODY_SITE_ID", "Mindbody__SiteId"),
            ("MINDBODY_USERNAME", "Mindbody__Username"), ("MINDBODY_PASSWORD", "Mindbody__Password"),
        })
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(key)))
            {
                System.Environment.SetEnvironmentVariable(key, value);
            }
        }
        _application = new WebApplicationFactory<Program>();

    }
}
