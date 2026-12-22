using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseUrl_UsesBaseUrlOverrideVerbatim()
    {
        var options = new MaxioOptions { BaseUrl = "https://billing.example.test/api", Subdomain = "ignored" };

        Assert.Equal("https://billing.example.test/api/", options.ResolveBaseUrl());
    }

    [Fact]
    public void ResolveBaseUrl_KeepsBaseUrlThatAlreadyEndsWithSlash()
    {
        var options = new MaxioOptions { BaseUrl = "https://billing.example.test/" };

        Assert.Equal("https://billing.example.test/", options.ResolveBaseUrl());
    }

    [Fact]
    public void ResolveBaseUrl_DerivesFromSubdomainUsingSpecServerTemplate()
    {
        var options = new MaxioOptions { Subdomain = "your-site" };

        // Server template from the Maxio OpenAPI specification: https://{site}.chargify.com
        Assert.Equal("https://your-site.chargify.com/", options.ResolveBaseUrl());
    }

    [Fact]
    public void ResolveBaseUrl_Throws_WhenNeitherBaseUrlNorSubdomainIsSet()
    {
        var options = new MaxioOptions();

        var exception = Assert.Throws<InvalidOperationException>(() => options.ResolveBaseUrl());
        Assert.Contains("Maxio:BaseUrl", exception.Message);
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }

    [Fact]
    public void Validate_Throws_WhenApiKeyMissing()
    {
        var options = new MaxioOptions { Subdomain = "your-site" };

        var exception = Assert.Throws<InvalidOperationException>(() => options.Validate());
        Assert.Contains("Maxio:ApiKey", exception.Message);
    }

    [Fact]
    public void Validate_Passes_WhenSubdomainAndApiKeyAreSet()
    {
        var options = new MaxioOptions { Subdomain = "your-site", ApiKey = "test-key" };

        options.Validate(); // does not throw
    }

    [Fact]
    public void Validate_Passes_WhenOnlyBaseUrlAndApiKeyAreSet()
    {
        var options = new MaxioOptions { BaseUrl = "https://billing.example.test", ApiKey = "test-key" };

        options.Validate(); // does not throw
    }
}