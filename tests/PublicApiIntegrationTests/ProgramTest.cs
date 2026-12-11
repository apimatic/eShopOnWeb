using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    static ProgramTest()
    {
        // The sandbox credentials come from the environment (names only here); the app reads them from the Maxio: section.
        Map("MAXIO_API_KEY", "Maxio__ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", "Maxio__Subdomain");
        Map("MAXIO_ENVIRONMENT", "Maxio__Environment");
    }

    private static void Map(string from, string to)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(to)))
            Environment.SetEnvironmentVariable(to, Environment.GetEnvironmentVariable(from));
    }

    public static T Service<T>() where T : notnull => _application.Services.GetRequiredService<T>();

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
        _application = new WebApplicationFactory<Program>();

    }
}
