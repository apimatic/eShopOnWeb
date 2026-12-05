using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    // The host refuses to start without Maxio settings. The tests never call Maxio: they take the
    // real settings from the environment when present, otherwise use inert placeholders.
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", System.Environment.GetEnvironmentVariable("MAXIO_API_KEY") ?? "test-placeholder");
            builder.UseSetting("Maxio:Subdomain", System.Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN") ?? "test-placeholder");
        });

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
        _application = Create();

    }
}
