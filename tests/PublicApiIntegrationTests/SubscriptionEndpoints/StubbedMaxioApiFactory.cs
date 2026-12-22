using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// WebApplicationFactory whose Maxio client is a singleton over the stub transport, so no test
/// ever contacts the real billing provider. The replacement registration wins over the one
/// AddMaxioAdvancedBillingClient makes (last registration resolves).
/// </summary>
internal sealed class StubbedMaxioApiFactory : WebApplicationFactory<Program>
{
    public StubMaxioHandler Stub { get; }

    public StubbedMaxioApiFactory(StubMaxioHandler stub)
    {
        Stub = stub;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(_ => new MaxioAdvancedBillingClient(
                new HttpClient(Stub),
                new MaxioAdvancedBillingClientOptions
                {
                    // Every credential the operations under test require is set, even against a
                    // stub — an unset one throws AuthSchemeException before the stub sees anything.
                    BasicAuth = new BasicAuthCredentials { Username = "test-placeholder-key", Password = "x" },
                    Timeout = TimeSpan.FromSeconds(5)
                }));
        });
    }
}