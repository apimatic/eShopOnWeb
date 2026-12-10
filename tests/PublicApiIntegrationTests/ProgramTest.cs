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
        // The Maxio sandbox settings come from the environment (never from a file in the repository).
        Map("MAXIO_API_KEY", "Maxio__ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        Map("MAXIO_ENVIRONMENT", "Maxio__Environment");

        _application = new WebApplicationFactory<Program>();

    }

    private static void Map(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && System.Environment.GetEnvironmentVariable(to) is null)
            System.Environment.SetEnvironmentVariable(to, value);
    }
}
