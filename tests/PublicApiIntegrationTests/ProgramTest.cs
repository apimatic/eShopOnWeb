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
        // The host refuses to start without the Mindbody settings. Pass the sandbox credentials the
        // environment already holds (MINDBODY_*) on to the Mindbody: configuration section.
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            var target = $"Mindbody__{key}";
            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(target)))
            {
                var source = System.Environment.GetEnvironmentVariable($"MINDBODY_{key.ToUpperInvariant().Replace("APIKEY", "API_KEY").Replace("SITEID", "SITE_ID")}");
                if (!string.IsNullOrWhiteSpace(source))
                {
                    System.Environment.SetEnvironmentVariable(target, source);
                }
            }
        }

        _application = new WebApplicationFactory<Program>();

    }
}
