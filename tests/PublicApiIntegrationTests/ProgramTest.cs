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
                // Pin the test host to plain HTTP. When the surrounding environment
                // exports ASPNETCORE_URLS with an HTTPS endpoint, the app's HTTPS
                // redirection middleware 307-redirects the test client and the
                // Authorization header is dropped on the cross-origin redirect,
                // which would turn every authorized request into a 401.
                builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://localhost:0");
            });
    }
}
