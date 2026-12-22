using System;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Microsoft.eShopWeb.FunctionalTests.Web;

/// <summary>
/// Helpers for pointing test clients at the test server's https endpoint.
/// </summary>
internal static class WebApplicationFactoryExtensions
{
    /// <summary>
    /// Returns the https endpoint the test server advertises for the app, or null when it
    /// cannot be determined. The app's own HTTPS redirection reveals it: any http request is
    /// 307-redirected to the https endpoint, whose Location header is the address to use.
    /// Tests that assert on final responses (with redirects disabled) must target https
    /// directly — otherwise the 307 from UseHttpsRedirection is what they observe.
    /// </summary>
    public static Uri? GetHttpsAddress<TEntryPoint>(this WebApplicationFactory<TEntryPoint> factory)
        where TEntryPoint : class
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
}