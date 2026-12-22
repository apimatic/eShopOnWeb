using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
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
            // The app uses UseHttpsRedirection. When the test client requests over http,
            // it receives a 307 redirect and HttpClient strips the Authorization header
            // when following it across schemes, which makes every token-based request
            // fail with 401. Requesting https directly avoids the redirect (TestServer
            // accepts any scheme) so bearer tokens reach the endpoints intact.
            client.BaseAddress = new Uri("https://localhost");
            return client;
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}
