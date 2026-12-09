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
        // The billing tests talk to the real Maxio sandbox. Its settings come from the environment
        // (the Maxio__* form of the Maxio:* keys), filled here from the sandbox variables; nothing is stored in the repo.
        Copy("MAXIO_API_KEY", "Maxio__ApiKey");
        Copy("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        Copy("MAXIO_ENVIRONMENT", "Maxio__Environment");
        _application = new WebApplicationFactory<Program>();

    }

    private static void Copy(string from, string to)
    {
        var value = System.Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(to)))
            System.Environment.SetEnvironmentVariable(to, value);
    }
}
