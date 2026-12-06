using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = CreateApplication();

    /// <summary>
    /// The API refuses to start without its Maxio settings. They are mapped, at run time, from the sandbox
    /// environment variables (no value is stored in the repository).
    /// </summary>
    private static WebApplicationFactory<Program> CreateApplication()
    {
        MaxioTestSettings.MapFromSandboxEnvironment();
        return new WebApplicationFactory<Program>();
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

public static class MaxioTestSettings
{
    public static void MapFromSandboxEnvironment()
    {
        Map("Maxio__ApiKey", "MAXIO_API_KEY");
        Map("Maxio__Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Map("Maxio__Environment", "MAXIO_ENVIRONMENT");
    }

    private static void Map(string setting, string source)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(setting)))
        {
            System.Environment.SetEnvironmentVariable(setting, System.Environment.GetEnvironmentVariable(source));
        }
    }
}
