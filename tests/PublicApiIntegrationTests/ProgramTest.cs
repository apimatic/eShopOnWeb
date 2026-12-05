using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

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

    // Maxio sandbox settings come from the environment (never from repo files).
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", System.Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
            builder.UseSetting("Maxio:Subdomain", System.Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
            builder.UseSetting("Maxio:Environment", System.Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"));
        });

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();

    }
}
