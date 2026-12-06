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
        // The host refuses to start without Maxio settings. Tests that never reach Maxio only need
        // non-blank placeholders; real sandbox settings (user-secrets / environment) win when present.
        foreach (var key in new[] { "Maxio__ApiKey", "Maxio__Subdomain", "Maxio__Environment" })
        {
            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(key)))
                System.Environment.SetEnvironmentVariable(key, key == "Maxio__Environment" ? "US" : "placeholder");
        }
        _application = new WebApplicationFactory<Program>();

    }
}
