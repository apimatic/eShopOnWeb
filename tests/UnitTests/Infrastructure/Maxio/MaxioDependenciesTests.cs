using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.Infrastructure;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Credential fail-fast (maxio-advanced-billing-plan.md §5 row 1): the host must refuse to
/// start when a required Maxio: key is missing or whitespace — the SDK checks credential
/// presence, never content, so only an explicit check prevents a production AuthSchemeException
/// on the first call. Messages name the configuration key and never echo a value.
/// </summary>
public class MaxioDependenciesTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
    {
        var data = new List<KeyValuePair<string, string?>>();
        foreach (var (key, value) in values)
        {
            data.Add(new KeyValuePair<string, string?>(key, value));
        }

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    [Fact]
    public void RefusesToStart_WhenApiKeyMissing()
    {
        var config = Config(
            ("Maxio:Subdomain", "test-site"),
            ("Maxio:ProductFamilyHandle", "test-family"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => Dependencies.ConfigureMaxioServices(config, new ServiceCollection()));

        Assert.Contains("Maxio:ApiKey", ex.Message);
    }

    [Fact]
    public void RefusesToStart_WhenApiKeyBlank()
    {
        var config = Config(
            ("Maxio:ApiKey", "   "),
            ("Maxio:Subdomain", "test-site"),
            ("Maxio:ProductFamilyHandle", "test-family"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => Dependencies.ConfigureMaxioServices(config, new ServiceCollection()));

        Assert.Contains("Maxio:ApiKey", ex.Message);
    }

    [Fact]
    public void RefusesToStart_WhenProductFamilyHandleMissing()
    {
        var config = Config(
            ("Maxio:ApiKey", "test-key"),
            ("Maxio:Subdomain", "test-site"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => Dependencies.ConfigureMaxioServices(config, new ServiceCollection()));

        Assert.Contains("Maxio:ProductFamilyHandle", ex.Message);
    }

    [Fact]
    public void RefusesToStart_WhenSubdomainAndBaseUrlBothMissing()
    {
        var config = Config(
            ("Maxio:ApiKey", "test-key"),
            ("Maxio:ProductFamilyHandle", "test-family"));

        var ex = Assert.Throws<InvalidOperationException>(
            () => Dependencies.ConfigureMaxioServices(config, new ServiceCollection()));

        Assert.Contains("Maxio:Subdomain", ex.Message);
    }

    [Fact]
    public void AcceptsBaseUrlOverride_WithoutSubdomain()
    {
        var config = Config(
            ("Maxio:ApiKey", "test-key"),
            ("Maxio:ProductFamilyHandle", "test-family"),
            ("Maxio:BaseUrl", "https://sandbox.example.com"));

        var services = new ServiceCollection();
        Dependencies.ConfigureMaxioServices(config, services);

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        Assert.Equal("test-key", options.ApiKey);
        Assert.Equal("https://sandbox.example.com", options.BaseUrl);
    }

    [Fact]
    public void BindsFullSection_WhenConfigured()
    {
        var config = Config(
            ("Maxio:ApiKey", "test-key"),
            ("Maxio:Subdomain", "test-site"),
            ("Maxio:ProductFamilyHandle", "test-family"));

        var services = new ServiceCollection();
        Dependencies.ConfigureMaxioServices(config, services);

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        Assert.Equal("test-site", options.Subdomain);
        Assert.Equal("test-family", options.ProductFamilyHandle);
        Assert.Null(options.BaseUrl);
    }
}