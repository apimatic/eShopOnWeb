using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioOptionsTests
{
    private static MaxioOptions Bind(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        return services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<MaxioOptions>>().CurrentValue;
    }

    [Fact]
    public void BindsTheDocumentedKeysOfTheMaxioSection()
    {
        var options = Bind(new()
        {
            ["Maxio:ApiKey"] = "key-123",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "plans",
            ["Maxio:BaseUrl"] = "https://maxio.example.test/root"
        });

        Assert.Equal("key-123", options.ApiKey);
        Assert.Equal("acme", options.Subdomain);
        Assert.Equal("plans", options.ProductFamilyHandle);
        Assert.Equal("https://maxio.example.test/root", options.BaseUrl);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com")]
    [InlineData("", "https://acme.chargify.com")]
    [InlineData("US", "https://acme.chargify.com")]
    [InlineData("us", "https://acme.chargify.com")]
    [InlineData("EU", "https://acme.ebilling.maxio.com")]
    public void DerivesTheBaseUrlFromSubdomainAndEnvironment(string? environment, string expected)
    {
        var options = Bind(new()
        {
            ["Maxio:ApiKey"] = "key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "plans",
            ["Maxio:Environment"] = environment
        });

        Assert.Equal(expected, options.ResolveBaseUrl());
    }

    [Theory]
    [InlineData("http://localhost:9090")]
    [InlineData("https://maxio.example.test/prefix/")]
    public void BaseUrlOverrideIsUsedVerbatimInsteadOfTheSubdomain(string baseUrl)
    {
        var options = Bind(new()
        {
            ["Maxio:ApiKey"] = "key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:Environment"] = "EU",
            ["Maxio:ProductFamilyHandle"] = "plans",
            ["Maxio:BaseUrl"] = baseUrl
        });

        Assert.Equal(baseUrl, options.ResolveBaseUrl());
    }

    [Fact]
    public void SubdomainIsNotNeededWhenBaseUrlIsSet()
    {
        var options = Bind(new()
        {
            ["Maxio:ApiKey"] = "key",
            ["Maxio:ProductFamilyHandle"] = "plans",
            ["Maxio:BaseUrl"] = "http://localhost:9090"
        });

        Assert.Equal("http://localhost:9090", options.ResolveBaseUrl());
    }

    [Fact]
    public void ReportsEveryMissingKeyByNameAndNeverByValue()
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Bind(new() { ["Maxio:Subdomain"] = "" }));

        Assert.Contains(ex.Failures, f => f.Contains("Maxio:ApiKey"));
        Assert.Contains(ex.Failures, f => f.Contains("Maxio:Subdomain"));
        Assert.Contains(ex.Failures, f => f.Contains("Maxio:ProductFamilyHandle"));
    }

    [Theory]
    [InlineData("Maxio:Subdomain", "acme.evil.example/")]
    [InlineData("Maxio:Subdomain", "acme.chargify.com")]
    [InlineData("Maxio:Subdomain", "https://acme")]
    [InlineData("Maxio:Environment", "MARS")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    [InlineData("Maxio:BaseUrl", "ftp://maxio.example.test")]
    [InlineData("Maxio:PaymentCollectionMethod", "barter")]
    [InlineData("Maxio:TimeoutSeconds", "0")]
    [InlineData("Maxio:MaxRetries", "99")]
    public void RejectsInvalidSettings(string key, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "secret-key-value",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "plans",
            [key] = value
        };

        var ex = Assert.Throws<OptionsValidationException>(() => Bind(settings));

        Assert.Contains(ex.Failures, f => f.Contains(key));
        Assert.DoesNotContain("secret-key-value", ex.Message);
    }
}
