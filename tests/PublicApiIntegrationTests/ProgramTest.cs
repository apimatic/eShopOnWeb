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
        // Maxio sandbox settings: map the sandbox environment variables onto the Maxio: configuration keys.
        MapEnv("MAXIO_API_KEY", "Maxio__ApiKey");
        MapEnv("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        MapEnv("MAXIO_ENVIRONMENT", "Maxio__Environment");
        _application = new WebApplicationFactory<Program>();

    }

    private static void MapEnv(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(to)))
            System.Environment.SetEnvironmentVariable(to, value);
    }
}
