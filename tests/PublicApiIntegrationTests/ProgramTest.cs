using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    /// <summary>
    /// The host refuses to start without Mindbody settings. These defaults are obvious placeholders, not credentials:
    /// tests that never reach Mindbody do not need real ones (the sandbox tests supply real ones from the environment).
    /// </summary>
    public static WebApplicationFactory<Program> Create(
        string apiKey = "placeholder-api-key", string siteId = "1",
        string username = "placeholder-user", string password = "placeholder-password") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mindbody:ApiKey", apiKey);
            builder.UseSetting("Mindbody:SiteId", siteId);
            builder.UseSetting("Mindbody:Username", username);
            builder.UseSetting("Mindbody:Password", password);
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
