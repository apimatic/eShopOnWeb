using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    // PublicApi refuses to start without its Maxio settings. These tests never call Maxio, so they get
    // placeholders (not real values) that point at a host name that can never resolve.
    private static readonly Dictionary<string, string?> _maxioPlaceholders = new()
    {
        ["Maxio:ApiKey"] = "test-api-key-placeholder",
        ["Maxio:Subdomain"] = "",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "https://maxio.invalid",
    };

    private static WebApplicationFactory<Program> _application = NewApplication();

    private static WebApplicationFactory<Program> NewApplication() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(_maxioPlaceholders)));

    public static HttpClient NewClient
    {
        get
        {
            // HTTPS base address: with an http one, UseHttpsRedirection redirects whenever an HTTPS port is
            // known (e.g. ASPNETCORE_URLS is set on the machine) and the redirect drops the bearer token.
            return _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new System.Uri("https://localhost") });
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = NewApplication();

    }
}
