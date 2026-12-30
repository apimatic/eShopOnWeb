using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;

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
        // The API refuses to start without the Maxio:* settings. Take them from the PublicApi user-secrets
        // (never from a file in the repo) and hand them to the test host as environment variables.
        var secrets = new ConfigurationBuilder().AddUserSecrets(typeof(Program).Assembly, optional: true).Build();
        foreach (var key in new[] { "ApiKey", "Subdomain", "Environment", "BaseUrl" })
        {
            var envName = "Maxio__" + key;
            var value = secrets["Maxio:" + key];
            if (!string.IsNullOrEmpty(value) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envName)))
                Environment.SetEnvironmentVariable(envName, value);
        }

        _application = new WebApplicationFactory<Program>();
    }
}
