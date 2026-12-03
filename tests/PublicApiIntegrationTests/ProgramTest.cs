using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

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

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();

    }

    /// <summary>
    /// The studio tests talk to the Mindbody sandbox. Settings come from the Mindbody: configuration
    /// section (user-secrets locally); where they are not set, the sandbox variables of the environment fill them.
    /// </summary>
    public static WebApplicationFactory<Program> Create(System.Action<IWebHostBuilder>? configure = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        configure?.Invoke(builder);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var fromEnvironment = new Dictionary<string, string?>();
            void Fill(string key, string variable)
            {
                var value = System.Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) fromEnvironment[key] = value;
            }
            Fill("Mindbody:ApiKey", "MINDBODY_API_KEY");
            Fill("Mindbody:SiteId", "MINDBODY_SITE_ID");
            Fill("Mindbody:Username", "MINDBODY_USERNAME");
            Fill("Mindbody:Password", "MINDBODY_PASSWORD");
            // placed first: an explicit Mindbody: setting (user-secrets, appsettings) still wins
            config.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = fromEnvironment });
        });
    });
}
