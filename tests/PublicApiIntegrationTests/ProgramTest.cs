using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PublicApiIntegrationTests.Billing;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    // Maxio is faked at the SDK's HttpClient seam: no test needs real credentials or reaches the network.
    private static WebApplicationFactory<Program> _application = MaxioTestHost.Create(new FakeMaxio(MaxioTestHost.TestFamilyHandle));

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
        _application = MaxioTestHost.Create(new FakeMaxio(MaxioTestHost.TestFamilyHandle));

    }
}
