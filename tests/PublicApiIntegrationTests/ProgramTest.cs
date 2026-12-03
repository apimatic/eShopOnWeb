using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program>? _application;

    public static HttpClient NewClient
    {
        get
        {
            return (_application ??= new WebApplicationFactory<Program>()).CreateClient();
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The Maxio sandbox settings for the host under test: Maxio__* if already present, else the MAXIO_* variables.
        Supply("Maxio__ApiKey", "MAXIO_API_KEY");
        Supply("Maxio__Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Supply("Maxio__Environment", "MAXIO_ENVIRONMENT");

        _application = new WebApplicationFactory<Program>();
    }

    private static void Supply(string key, string fallback)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)))
        {
            Environment.SetEnvironmentVariable(key, Environment.GetEnvironmentVariable(fallback));
        }
    }
}
