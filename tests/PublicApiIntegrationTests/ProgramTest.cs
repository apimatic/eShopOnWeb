using System;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    /// <summary>A stand-in key so the host starts on machines without Spinwheel credentials. Not a secret.</summary>
    private const string PlaceholderKey = "not-configured";

    private static WebApplicationFactory<Program> _application = null!;

    /// <summary>
    /// The Spinwheel sandbox key as the app sees it (user-secrets of PublicApi, or Spinwheel__ApiKey);
    /// null when this machine has none, in which case the sandbox tests are reported inconclusive.
    /// </summary>
    public static string? SpinwheelApiKey { get; private set; }

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    public static IServiceProvider Services => _application.Services;

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        var probe = new ConfigurationBuilder()
            .AddUserSecrets(typeof(Program).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();
        SpinwheelApiKey = string.IsNullOrWhiteSpace(probe["Spinwheel:ApiKey"]) ? null : probe["Spinwheel:ApiKey"];
        if (SpinwheelApiKey is null)
        {
            // The app refuses to start without a key; give it a placeholder so the non-Spinwheel tests still run.
            Environment.SetEnvironmentVariable("Spinwheel__ApiKey", PlaceholderKey);
        }

        _application = new WebApplicationFactory<Program>();
    }

    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        _application?.Dispose();
    }
}
