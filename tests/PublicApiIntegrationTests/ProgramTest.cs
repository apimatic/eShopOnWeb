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
        // The host refuses to start without PayPal settings. These tests never call PayPal, so placeholders
        // (not real credentials) are supplied only when the environment has none.
        static void Default(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(name)))
                System.Environment.SetEnvironmentVariable(name, value);
        }
        Default("PAYPAL_CLIENT_ID", "test-client-id");
        Default("PAYPAL_CLIENT_SECRET", "test-client-secret");
        Default("PAYPAL_ENVIRONMENT", "sandbox");
        Default("PAYPAL_CURRENCY", "USD");
        _application = new WebApplicationFactory<Program>();

    }
}
