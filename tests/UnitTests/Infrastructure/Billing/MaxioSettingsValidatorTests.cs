using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSettingsValidatorTests
{
    private static MaxioSettings Valid() => new() { ApiKey = "k", Subdomain = "my-site", ProductFamilyHandle = "family" };

    [Fact]
    public void Accepts_complete_settings()
    {
        Assert.True(new MaxioSettingsValidator().Validate(null, Valid()).Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Refuses_a_missing_api_key_naming_the_key_but_not_the_value(string? apiKey)
    {
        var settings = Valid();
        settings.ApiKey = apiKey;

        var result = new MaxioSettingsValidator().Validate(null, settings);

        Assert.True(result.Failed);
        Assert.Contains("Maxio:ApiKey", result.FailureMessage);
    }

    [Fact]
    public void Requires_a_subdomain_unless_a_base_url_override_is_set()
    {
        var settings = Valid();
        settings.Subdomain = null;
        Assert.Contains("Maxio:Subdomain", new MaxioSettingsValidator().Validate(null, settings).FailureMessage);

        settings.BaseUrl = "https://proxy.example.com";
        Assert.True(new MaxioSettingsValidator().Validate(null, settings).Succeeded);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://example.com")]
    public void Refuses_an_invalid_base_url(string baseUrl)
    {
        var settings = Valid();
        settings.BaseUrl = baseUrl;

        Assert.Contains("Maxio:BaseUrl", new MaxioSettingsValidator().Validate(null, settings).FailureMessage);
    }

    [Fact]
    public void Refuses_a_url_in_place_of_a_subdomain()
    {
        var settings = Valid();
        settings.Subdomain = "https://my-site.chargify.com";

        Assert.Contains("Maxio:Subdomain", new MaxioSettingsValidator().Validate(null, settings).FailureMessage);
    }

    [Fact]
    public void Requires_a_product_family_handle()
    {
        var settings = Valid();
        settings.ProductFamilyHandle = " ";

        Assert.Contains("Maxio:ProductFamilyHandle", new MaxioSettingsValidator().Validate(null, settings).FailureMessage);
    }

    [Fact]
    public void Refuses_an_unknown_payment_collection_method()
    {
        var settings = Valid();
        settings.PaymentCollectionMethod = "cash";

        Assert.Contains("Maxio:PaymentCollectionMethod", new MaxioSettingsValidator().Validate(null, settings).FailureMessage);
    }
}
