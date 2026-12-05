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
        // The host refuses to start without the Mindbody settings. These tests never reach Mindbody, so placeholders
        // fill in only what the machine (user-secrets, environment) does not already supply.
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            var name = "Mindbody__" + key;
            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(name)))
                System.Environment.SetEnvironmentVariable(name, "placeholder-" + key.ToLowerInvariant());
        }

        _application = new WebApplicationFactory<Program>();

    }
}
