using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioServices = MaxioAdvancedBilling.ServiceCollectionExtensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi on top of a <see cref="FakeMaxio"/>, with a clock that can be moved.</summary>
public sealed class BillingTestHost : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;

    public BillingTestHost(Dictionary<string, string?>? settings = null)
    {
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public FakeMaxio Maxio { get; } = new();
    public MovableClock Clock { get; } = new();

    /// <summary>The in-memory database is shared by all hosts, so every test uses a user of its own.</summary>
    public string UserName { get; } = $"user-{Guid.NewGuid():N}@example.com";

    public HttpClient ClientFor(string userName)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddHttpClient(MaxioServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }

    public sealed class MovableClock : TimeProvider
    {
        private TimeSpan _offset;

        public void Advance(TimeSpan by) => _offset += by;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
    }
}
