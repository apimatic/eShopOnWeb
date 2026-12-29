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
        // Non-secret placeholders so startup validation of the Maxio: section passes; these tests make no Maxio call.
        System.Environment.SetEnvironmentVariable("Maxio__ApiKey", "test-placeholder");
        System.Environment.SetEnvironmentVariable("Maxio__Subdomain", "test-placeholder");
        System.Environment.SetEnvironmentVariable("Maxio__ProductFamilyHandle", "test-placeholder");
        _application = new WebApplicationFactory<Program>();
    }
}
