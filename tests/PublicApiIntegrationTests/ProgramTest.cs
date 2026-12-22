using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                // Force an HTTP-only endpoint for the in-memory test host. If an HTTPS
                // endpoint is advertised (e.g. via an ASPNETCORE_URLS environment
                // variable), UseHttpsRedirection issues a cross-origin 307 redirect for
                // the HTTP test requests, and .NET's HttpClient strips the Authorization
                // header on cross-origin redirects — making every authenticated request
                // fail with 401. With HTTP-only there is nothing to redirect to.
                builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://localhost");
            });
    }
}
