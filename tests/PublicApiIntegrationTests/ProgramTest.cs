using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

    // The host refuses to start without Maxio settings; tests never call Maxio, so inert
    // placeholders (not real credentials) are supplied when nothing else configured them.
    private static WebApplicationFactory<Program> CreateApplication()
    {
        SetIfMissing("Maxio__ApiKey", "test-placeholder");
        SetIfMissing("Maxio__Subdomain", "test-placeholder");
        SetIfMissing("Maxio__ProductFamilyHandle", "test-placeholder");
        return new WebApplicationFactory<Program>();
    }

    private static void SetIfMissing(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(name)))
            System.Environment.SetEnvironmentVariable(name, value);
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
        _application = CreateApplication();
    }
}
