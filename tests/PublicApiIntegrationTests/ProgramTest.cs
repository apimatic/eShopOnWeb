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
        // Bind http-only: when the test server also binds an https port on a different
        // port number, UseHttpsRedirection issues a 307 and .NET's HttpClient strips the
        // Authorization header on redirects to a different authority (port), making every
        // token-authenticated test fail with a spurious 401.
        _application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("urls", "http://localhost:0"));
    }
}
