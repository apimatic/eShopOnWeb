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
        // The host refuses to start without PayPal settings. These are inert placeholders: no test calls PayPal.
        System.Environment.SetEnvironmentVariable("PayPal__ClientId", "test-placeholder-client");
        System.Environment.SetEnvironmentVariable("PayPal__ClientSecret", "test-placeholder-secret");
        System.Environment.SetEnvironmentVariable("PayPal__Environment", "sandbox");
        System.Environment.SetEnvironmentVariable("PayPal__Currency", "USD");
        _application = new WebApplicationFactory<Program>();

    }
}
