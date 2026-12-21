using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();
    private static string? _httpsOrigin;

    public static HttpClient NewClient
    {
        get
        {
            var client = _application.CreateClient();
            client.BaseAddress = new Uri(HttpsOrigin() + "/");
            return client;
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();
        _httpsOrigin = null;
    }

    /// <summary>
    /// The app calls UseHttpsRedirection(), so http requests are 307-redirected to the test
    /// host's https port — and .NET's HttpClient strips the Authorization header on that
    /// cross-origin redirect, which silently breaks every token-authenticated request.
    /// Resolve the https origin once (via an anonymous probe request's final URI) and let
    /// test clients address the host directly.
    /// </summary>
    private static string HttpsOrigin()
    {
        if (_httpsOrigin is null)
        {
            using var probe = _application.CreateClient()
                .GetAsync("api/catalog-brands")
                .GetAwaiter()
                .GetResult();

            var finalUri = probe.RequestMessage?.RequestUri;
            _httpsOrigin = finalUri is not null && finalUri.Scheme == "https"
                ? finalUri.GetLeftPart(UriPartial.Authority)
                : _application.CreateClient().BaseAddress!.ToString().TrimEnd('/');
        }

        return _httpsOrigin;
    }
}