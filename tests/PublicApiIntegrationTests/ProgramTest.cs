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

            // The app calls UseHttpsRedirection() and TestServer has no https endpoint of
            // its own, so a plain http request would be 307-redirected — and HttpClient
            // strips the Authorization header when a redirect changes the origin, making
            // every token-bearing request arrive unauthenticated (401). Using an https
            // BaseAddress lets requests reach the app directly with their bearer token.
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
