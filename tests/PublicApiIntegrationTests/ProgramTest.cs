using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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
        // The Mindbody sandbox credentials come from the environment (never from a file in the repository).
        // Without them the host still needs complete Mindbody settings to start; the sandbox tests then skip themselves.
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            var source = Environment.GetEnvironmentVariable("MINDBODY_" + key.ToUpperInvariant().Replace("APIKEY", "API_KEY").Replace("SITEID", "SITE_ID"));
            Environment.SetEnvironmentVariable("Mindbody__" + key, string.IsNullOrWhiteSpace(source) ? "not-configured" : source);
        }
        SandboxConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_API_KEY"))
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_SITE_ID"))
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_USERNAME"))
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MINDBODY_PASSWORD"));
        _application = new WebApplicationFactory<Program>();
    }

    public static IServiceProvider Services => _application.Services;

    public static bool SandboxConfigured { get; private set; }
}
