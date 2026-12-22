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
            var client = _application.CreateClient();

            // The test server advertises both http and https addresses. A request sent to the
            // http address trips UseHttpsRedirection, and HttpClient strips the Authorization
            // header when following the 307 across a scheme change — which breaks token-
            // authenticated tests. Point the client at the server's https endpoint so requests
            // arrive exactly as sent (mirroring how production callers reach the API over https).
            var httpsAddress = GetHttpsAddress(_application);
            if (httpsAddress is not null)
            {
                client.BaseAddress = httpsAddress;
            }

            return client;
        }
    }

    /// <summary>
    /// Returns the https endpoint the test server advertises for the app, or null when it
    /// cannot be determined. The app's own HTTPS redirection reveals it: any http request is
    /// 307-redirected to the https endpoint, whose Location header is the address to use.
    /// </summary>
    internal static Uri? GetHttpsAddress(WebApplicationFactory<Program> factory)
    {
        using var probeClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = probeClient.GetAsync("/").GetAwaiter().GetResult();

        var location = response.Headers.Location;
        if (location is null || !location.IsAbsoluteUri)
        {
            return null;
        }

        return new UriBuilder(location)
        {
            Path = "/",
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}