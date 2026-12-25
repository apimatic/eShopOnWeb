using System;
using System.Net.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;

namespace PublicApiIntegrationTests;

public static class ProgramTest
{
    private static readonly WebApplicationFactory<Program> Application = new TestApplication();

    public static HttpClient NewClient => Application.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private sealed class TestApplication : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder) => base.CreateHost(builder.UseEnvironment("Testing"));
    }
}
