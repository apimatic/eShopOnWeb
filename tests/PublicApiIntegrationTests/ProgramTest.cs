using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    public static WebApplicationFactory<Program> Application => _application;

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
        _application = Create();
    }

    /// <summary>
    /// The Mindbody sandbox credentials are read from the environment variables the task names and handed to the
    /// app's Mindbody: section (as Mindbody__* variables, which the app's configuration reads). Without them the app
    /// falls back to its own configuration (user-secrets).
    /// </summary>
    public static WebApplicationFactory<Program> Create(Action<IWebHostBuilder>? configure = null)
    {
        MapSandboxCredentials();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder => configure?.Invoke(builder));
    }

    private static void MapSandboxCredentials()
    {
        void Map(string from, string to)
        {
            var value = Environment.GetEnvironmentVariable(from);
            if (!string.IsNullOrWhiteSpace(value) && Environment.GetEnvironmentVariable(to) == null)
                Environment.SetEnvironmentVariable(to, value);
        }
        Map("MINDBODY_API_KEY", "Mindbody__ApiKey");
        Map("MINDBODY_SITE_ID", "Mindbody__SiteId");
        Map("MINDBODY_USERNAME", "Mindbody__Username");
        Map("MINDBODY_PASSWORD", "Mindbody__Password");
    }

    /// <summary>Builds a host while the given Mindbody__ variables are set (the app reads its settings at start-up).</summary>
    public static WebApplicationFactory<Program> CreateWith(IDictionary<string, string?> mindbodyEnvironment)
    {
        MapSandboxCredentials();
        var previous = new Dictionary<string, string?>();
        foreach (var (key, value) in mindbodyEnvironment)
        {
            previous[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }
        try
        {
            var factory = new WebApplicationFactory<Program>();
            _ = factory.Server; // start the host now, while the variables are set
            return factory;
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }
}
