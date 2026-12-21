using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Build();

    /// <summary>
    /// The real sandbox key when <c>SPINWHEEL_API_KEY</c> is set (so the Spinwheel integration tests
    /// hit the real sandbox); a harmless placeholder otherwise, which is enough to satisfy the
    /// startup credential check for tests that never call Spinwheel.
    /// </summary>
    public static bool HasRealSpinwheelKey =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY"));

    public static HttpClient NewClient => _application.CreateClient();

    private static WebApplicationFactory<Program> Build()
    {
        var apiKey = Environment.GetEnvironmentVariable("SPINWHEEL_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            apiKey = "test-dummy-key";
        }

        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("Spinwheel:ApiKey", apiKey));
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Build();
    }
}
