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
        // The API refuses to start without its Maxio settings. They come from the sandbox
        // environment variables of the machine running the tests, never from a file.
        CopyEnv("MAXIO_API_KEY", "Maxio__ApiKey");
        CopyEnv("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        CopyEnv("MAXIO_ENVIRONMENT", "Maxio__Environment");

        _application = new WebApplicationFactory<Program>();

    }

    private static void CopyEnv(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
            System.Environment.SetEnvironmentVariable(to, value);
    }
}
