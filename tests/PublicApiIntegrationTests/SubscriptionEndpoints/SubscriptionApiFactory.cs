using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>PublicApi host whose Maxio client talks to <see cref="FakeMaxio"/> through Maxio:BaseUrl.</summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;

    public SubscriptionApiFactory(IDictionary<string, string?>? overrides = null)
    {
        _settings = new Dictionary<string, string?>(MaxioTestSettings.Values);
        _settings["Maxio:BaseUrl"] = FakeMaxio.BaseUrl;
        _settings["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle;
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            _settings[key] = value;
        }
    }

    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_settings));
        builder.ConfigureServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}
