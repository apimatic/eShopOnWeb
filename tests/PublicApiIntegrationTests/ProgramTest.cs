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
        // PublicApi refuses to start without Maxio settings; these tests never call Maxio, so placeholders suffice.
        System.Environment.SetEnvironmentVariable("Maxio__ApiKey", "placeholder-not-a-credential");
        System.Environment.SetEnvironmentVariable("Maxio__Subdomain", "placeholder");
        System.Environment.SetEnvironmentVariable("Maxio__ProductFamilyHandle", "placeholder");
        _application = new WebApplicationFactory<Program>();

    }
}
