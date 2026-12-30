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
            return _application.CreateClient();
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The Maxio settings come from the "Maxio" configuration section. The sandbox credentials live in the
        // MAXIO_* environment variables; expose them to the app under the section's keys for the test host.
        Map("MAXIO_API_KEY", "Maxio__ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        Map("MAXIO_ENVIRONMENT", "Maxio__Environment");

        _application = new WebApplicationFactory<Program>();

    }

    private static void Map(string from, string to)
    {
        var value = Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(to)))
        {
            Environment.SetEnvironmentVariable(to, value);
        }
    }
}
