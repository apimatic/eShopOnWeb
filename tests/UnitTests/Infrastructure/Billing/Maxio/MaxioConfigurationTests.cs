using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioConfigurationTests
{
    private static MaxioSettings Valid() => new()
    {
        ApiKey = "secret-value-123",
        Subdomain = "my-site",
        ProductFamilyHandle = "family",
    };

    [Fact]
    public void Validator_AcceptsCompleteSettings()
    {
        Assert.True(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validator_RefusesAMissingOrBlankApiKeyNamingTheKey(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.True(result.Failed);
        Assert.Contains("Maxio:ApiKey", result.FailureMessage);
    }

    [Fact]
    public void Validator_NeverEchoesTheSecret()
    {
        var settings = Valid();
        settings.ProductFamilyHandle = null;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.True(result.Failed);
        Assert.DoesNotContain("secret-value-123", result.FailureMessage);
    }

    [Fact]
    public void Validator_RequiresSubdomainOnlyWhenNoBaseUrlOverride()
    {
        var settings = Valid();
        settings.Subdomain = null;
        Assert.True(new MaxioSettingsValidator().Validate(null, settings).Failed);

        settings.BaseUrl = "https://billing-proxy.example.com";
        Assert.True(new MaxioSettingsValidator().Validate(null, settings).Succeeded);

        settings.BaseUrl = "not a url";
        Assert.True(new MaxioSettingsValidator().Validate(null, settings).Failed);
    }

    [Fact]
    public void ConfigureClient_DerivesTheSiteFromTheSubdomain()
    {
        var options = new MaxioAdvancedBillingClientOptions();

        MaxioServiceCollectionExtensions.ConfigureClient(options, Valid());

        Assert.Equal(ServerEnvironment.Us, options.Environment);
        Assert.Equal("my-site", options.Server.Production.Us.Site);
        Assert.Equal("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
        Assert.Equal("secret-value-123", options.BasicAuth!.Username);
        Assert.Equal("x", options.BasicAuth.Password);
        Assert.False(options.Logging.LogRequestBody);
    }

    [Fact]
    public void ConfigureClient_UsesTheBaseUrlOverrideVerbatim()
    {
        var settings = Valid();
        settings.BaseUrl = "https://billing-proxy.example.com/maxio";
        var options = new MaxioAdvancedBillingClientOptions();

        MaxioServiceCollectionExtensions.ConfigureClient(options, settings);

        Assert.Equal("https://billing-proxy.example.com/maxio", options.Server.Production.Us.BaseUrl);
    }

    [Fact]
    public void ConfigureClient_SelectsTheEuEnvironment()
    {
        var settings = Valid();
        settings.Environment = "EU";
        var options = new MaxioAdvancedBillingClientOptions();

        MaxioServiceCollectionExtensions.ConfigureClient(options, settings);

        Assert.Equal(ServerEnvironment.Eu, options.Environment);
        Assert.Equal("my-site", options.Server.Production.Eu.Site);
    }

    [Fact]
    public void Registration_FailsOnStartWithoutSettings()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<MaxioSettings>>().Value);

        Assert.Contains(ex.Failures, f => f.Contains("Maxio:ApiKey"));
    }

    [Fact]
    public void Registration_BindsTheMaxioSection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "k",
            ["Maxio:Subdomain"] = "site",
            ["Maxio:ProductFamilyHandle"] = "fam",
            ["Maxio:BaseUrl"] = "https://override.example.com",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);
        using var provider = services.BuildServiceProvider();

        var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
        var client = provider.GetRequiredService<MaxioAdvancedBillingClient>();

        Assert.Equal("fam", settings.ProductFamilyHandle);
        Assert.Equal("https://override.example.com", settings.BaseUrl);
        Assert.NotNull(client);
    }
}
