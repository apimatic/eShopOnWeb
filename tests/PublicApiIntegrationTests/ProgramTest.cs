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
            var client = _application.CreateClient();

            // The app has UseHttpsRedirection; the default http base address makes it 307-redirect
            // to https, and the Authorization header does not survive that cross-origin hop — every
            // [Authorize] endpoint would see an anonymous request (401). Talk https directly
            // (TestServer is scheme-agnostic).
            client.BaseAddress = new System.Uri("https://localhost");

            return client;
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}
