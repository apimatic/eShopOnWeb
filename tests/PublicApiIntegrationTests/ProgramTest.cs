using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;
using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = new();

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        }
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Jwt:SigningKey"] = "test-only-public-signing-key-not-for-real-use",
                ["Maxio:ApiKey"] = "test-only",
                ["Maxio:Subdomain"] = "test-only",
                ["Maxio:ProductFamilyHandle"] = "test-only",
                ["Maxio:BaseUrl"] = "https://billing.invalid"
            }));
            builder.ConfigureServices(services =>
            {
                var options = new MaxioAdvancedBillingClientOptions
                {
                    BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                    Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
                };
                options.Server.Production.Us.BaseUrl = "https://billing.invalid";
                services.RemoveAll<MaxioAdvancedBillingClient>();
                services.AddSingleton(new MaxioAdvancedBillingClient(new HttpClient(new NotFoundHandler()), options));
            });
        });

    }
}

internal sealed class NotFoundHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
}
