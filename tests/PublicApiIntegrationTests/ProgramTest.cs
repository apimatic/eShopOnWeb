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
            return _application.CreateClient(HttpsOptions);
        }
    }

    // Start on HTTPS so a redirect cannot discard the test client's bearer header.
    internal static WebApplicationFactoryClientOptions HttpsOptions =>
        new() { BaseAddress = new System.Uri("https://localhost") };

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}
