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
            // The API uses HTTPS redirection; starting on HTTPS keeps the
            // Authorization header from being dropped on the HTTP->HTTPS redirect.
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
