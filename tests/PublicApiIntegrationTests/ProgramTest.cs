using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    public static System.IServiceProvider Services => _application.Services;

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>
    /// True when a Spinwheel sandbox key is configured for the API (its user-secrets or the
    /// <c>Spinwheel__ApiKey</c> environment variable); the debt-manager tests need it.
    /// </summary>
    public static bool HasSpinwheelKey { get; private set; }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        var configured = new ConfigurationBuilder()
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables()
            .Build();
        HasSpinwheelKey = !string.IsNullOrWhiteSpace(configured["Spinwheel:ApiKey"]);

        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            if (!HasSpinwheelKey)
            {
                // Lets the host start (it refuses to without a key) so the catalog tests still run;
                // the debt-manager tests are then reported inconclusive. Not a credential.
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?> { ["Spinwheel:ApiKey"] = "not-configured" }));
            }
        });
    }
}
