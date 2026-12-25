using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using System;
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
        // This public sample key is used only for isolated test tokens.
        Environment.SetEnvironmentVariable("Jwt__SigningKey", AuthorizationConstants.JWT_SECRET_KEY);
        Environment.SetEnvironmentVariable("MAXIO_API_KEY", "test-only-not-a-real-credential");
        Environment.SetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN", "test-only");
        Environment.SetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY", "test-only");
        _application = new WebApplicationFactory<Program>();

    }
}
