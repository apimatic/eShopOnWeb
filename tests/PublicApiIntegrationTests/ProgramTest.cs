using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    /// <summary>
    /// The test server's https address. PublicApi redirects http → https (UseHttpsRedirection),
    /// and the Authorization header is dropped when the redirect is followed, so token-bearing
    /// tests must talk https from the start. An anonymous probe resolves the address — the
    /// redirect follow reveals it.
    /// </summary>
    private static Uri _serverBaseAddress = new("http://localhost/");

    public static HttpClient NewClient
    {
        get
        {
            var client = _application.CreateClient();
            client.BaseAddress = _serverBaseAddress;
            return client;
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

        var probe = _application.CreateClient()
            .GetAsync("api/catalog-brands")
            .GetAwaiter().GetResult();
        if (probe.RequestMessage?.RequestUri is { } serverUri)
        {
            _serverBaseAddress = new Uri($"{serverUri.Scheme}://{serverUri.Authority}/");
        }
    }
}