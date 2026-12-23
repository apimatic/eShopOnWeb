using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    /// <summary>
    /// Clients talk https, so UseHttpsRedirection never answers with a redirect: following one
    /// drops the Authorization header, which made authenticated tests fail with 401 on machines
    /// where an https port is configured (e.g. through ASPNETCORE_URLS).
    /// </summary>
    public static WebApplicationFactoryClientOptions ClientOptions => new()
    {
        BaseAddress = new System.Uri("https://localhost")
    };

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient(ClientOptions);
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>();

    }
}
