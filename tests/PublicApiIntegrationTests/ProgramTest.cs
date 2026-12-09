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

    public static IServiceProvider Services => _application.Services;

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        // The Maxio sandbox settings come from the environment; map them to the "Maxio:" configuration keys.
        MapEnv("MAXIO_API_KEY", "Maxio__ApiKey");
        MapEnv("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        MapEnv("MAXIO_ENVIRONMENT", "Maxio__Environment");
        _application = new WebApplicationFactory<Program>();
    }

    private static void MapEnv(string from, string to)
    {
        var value = Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(to)))
            Environment.SetEnvironmentVariable(to, value);
    }
}
