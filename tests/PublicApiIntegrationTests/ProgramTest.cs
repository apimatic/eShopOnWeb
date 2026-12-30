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
        // The sandbox credentials come from the environment (never from a file in the repo).
        // Maxio:* settings are fed from them; missing ones become obvious non-working placeholders
        // so the host can still start and the tests that never reach Maxio keep running.
        SetFrom("Maxio__ApiKey", "MAXIO_API_KEY", "not-configured");
        SetFrom("Maxio__Subdomain", "MAXIO_SITE_SUBDOMAIN", "not-configured");
        SetFrom("Maxio__Environment", "MAXIO_ENVIRONMENT", "US");

        _application = new WebApplicationFactory<Program>();
    }

    public static bool MaxioConfigured =>
        !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("MAXIO_API_KEY"))
        && !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));

    private static void SetFrom(string target, string source, string fallback)
    {
        var value = System.Environment.GetEnvironmentVariable(source);
        System.Environment.SetEnvironmentVariable(target, string.IsNullOrWhiteSpace(value) ? fallback : value);
    }
}
