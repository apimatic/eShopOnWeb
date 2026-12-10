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
        // The API refuses to start without Maxio settings. The sandbox credentials are only ever read
        // from the environment (never from a file in this repository) and handed to the `Maxio:` section.
        CopyEnvironmentVariable("MAXIO_API_KEY", "Maxio__ApiKey");
        CopyEnvironmentVariable("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        CopyEnvironmentVariable("MAXIO_ENVIRONMENT", "Maxio__Environment");
        _application = new WebApplicationFactory<Program>();

    }

    private static void CopyEnvironmentVariable(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
        {
            System.Environment.SetEnvironmentVariable(to, value);
        }
    }
}
