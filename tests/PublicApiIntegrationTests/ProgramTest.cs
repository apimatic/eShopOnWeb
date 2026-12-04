using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = null!;

    /// <summary>Maps the sandbox variables onto the Maxio:* configuration keys (values come from the environment, never from the repo).</summary>
    private static void ConfigureMaxioFromEnvironment()
    {
        void Map(string from, string to)
        {
            var value = System.Environment.GetEnvironmentVariable(from);
            if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(to)))
                System.Environment.SetEnvironmentVariable(to, value);
        }
        Map("MAXIO_API_KEY", "Maxio__ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        Map("MAXIO_ENVIRONMENT", "Maxio__Environment");
    }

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
        ConfigureMaxioFromEnvironment();
        _application = new WebApplicationFactory<Program>();

    }
}
