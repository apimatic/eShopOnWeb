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
        // The host refuses to start without the Mindbody settings. The sandbox credentials come from the
        // environment (or user-secrets); they are mapped onto the Mindbody: configuration section here.
        MapSetting("MINDBODY_API_KEY", "Mindbody__ApiKey");
        MapSetting("MINDBODY_SITE_ID", "Mindbody__SiteId");
        MapSetting("MINDBODY_USERNAME", "Mindbody__Username");
        MapSetting("MINDBODY_PASSWORD", "Mindbody__Password");

        _application = new WebApplicationFactory<Program>();

    }

    private static void MapSetting(string from, string to)
    {
        var value = Environment.GetEnvironmentVariable(from);
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(to)))
        {
            Environment.SetEnvironmentVariable(to, value);
        }
    }
}
