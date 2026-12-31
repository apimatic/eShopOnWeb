using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;
using System;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // Keep HTTP integration tests isolated from real user secrets and provider traffic.
        Environment.SetEnvironmentVariable("Maxio__ApiKey", "test-only");
        Environment.SetEnvironmentVariable("Maxio__Subdomain", "test-only");
        Environment.SetEnvironmentVariable("Maxio__ProductFamilyHandle", "test-only");
        Environment.SetEnvironmentVariable("Maxio__BaseUrl", "https://example.invalid");
        _application = new WebApplicationFactory<Program>();

    }
}
