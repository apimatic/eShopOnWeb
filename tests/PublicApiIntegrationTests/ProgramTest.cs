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
        // The Mindbody sandbox settings come from the environment (never from a file in the repository).
        // The host refuses to start without them, so a test run needs MINDBODY_* set (or user-secrets copied to them).
        CopySetting("MINDBODY_API_KEY", "Mindbody__ApiKey");
        CopySetting("MINDBODY_SITE_ID", "Mindbody__SiteId");
        CopySetting("MINDBODY_USERNAME", "Mindbody__Username");
        CopySetting("MINDBODY_PASSWORD", "Mindbody__Password");
        _application = new WebApplicationFactory<Program>();

    }

    private static void CopySetting(string from, string to)
    {
        var value = Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(to)))
        {
            Environment.SetEnvironmentVariable(to, value);
        }
    }
}
