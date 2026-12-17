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
        Environment.SetEnvironmentVariable("MAXIO_API_KEY", "test-api-key");
        Environment.SetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN", "test-site");
        Environment.SetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY", "test-family");
        Environment.SetEnvironmentVariable("Maxio__BaseUrl", "https://maxio.test");
        _application = new WebApplicationFactory<Program>();

    }
}
