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

            // The app uses UseHttpsRedirection, so the test host 307-redirects every http request
            // to https. HttpClient strips the Authorization header on that cross-origin redirect,
            // which makes JWT-protected endpoints return 401. Talk https directly instead.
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
