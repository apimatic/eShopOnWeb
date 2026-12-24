using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    // Start on HTTPS so a redirect cannot strip the bearer header.
    public static WebApplicationFactoryClientOptions HttpsOptions => new() { BaseAddress = new System.Uri("https://localhost") };

    public static HttpClient NewClient => _application.CreateClient(HttpsOptions);

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}
