using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // The API refuses to start without Spinwheel:ApiKey. Locally it comes from user-secrets; on a build agent
            // it can come from the SPINWHEEL_API_KEY environment variable (the value is never written to a file).
            var key = Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY");
            if (!string.IsNullOrWhiteSpace(key))
            {
                builder.ConfigureAppConfiguration(config =>
                    config.AddInMemoryCollection(new Dictionary<string, string?> { ["Spinwheel:ApiKey"] = key }));
            }
        });

    }
}
