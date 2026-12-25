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
            return _application.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost")
            });
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        Environment.SetEnvironmentVariable("Jwt__SigningKey", "test-only-signing-key-at-least-32-bytes-long");
        Environment.SetEnvironmentVariable("Maxio__ApiKey", "test-only");
        Environment.SetEnvironmentVariable("Maxio__Subdomain", "test-only");
        Environment.SetEnvironmentVariable("Maxio__ProductFamilyHandle", "test-only");
        _application = new WebApplicationFactory<Program>();

    }
}
