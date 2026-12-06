using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = null!;

    /// <summary>Maps the sandbox environment variables onto the Maxio: configuration keys (values never leave the environment).</summary>
    public static void MapMaxioEnvironment()
    {
        void Map(string from, string to)
        {
            var v = System.Environment.GetEnvironmentVariable(from);
            if (!string.IsNullOrWhiteSpace(v) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
                System.Environment.SetEnvironmentVariable(to, v);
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
        MapMaxioEnvironment();
        _application = new WebApplicationFactory<Program>();

    }
}
