using System;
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
        // These tests never call Mindbody, but the host refuses to start without Mindbody settings; real values
        // come from user-secrets / the environment, so only fill in what is absent (placeholders, not credentials).
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            var name = $"Mindbody__{key}";
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "not-used-in-tests");
        }
        _application = new WebApplicationFactory<Program>();

    }
}
