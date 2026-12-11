using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    // The Maxio sandbox settings come from the environment; nothing is stored in the repository.
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = Environment.GetEnvironmentVariable("MAXIO_API_KEY"),
                ["Maxio:Subdomain"] = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"),
                ["Maxio:Environment"] = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"),
            })));

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }
}
