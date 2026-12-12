using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.MaxioBilling;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.MaxioBilling;

public class MaxioConfigurationTests
{
    [Fact]
    public void MissingSettings_FailValidation_NamingTheKeys_NotTheValues()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = "   ",
            Subdomain = null,
            ProductFamilyHandle = "",
            BaseUrl = null,
        });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:ApiKey"));
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:Subdomain"));
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:ProductFamilyHandle"));
    }

    [Fact]
    public void ApiKeyIsNeverEchoedInValidationMessages()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = "super-secret-value",
            ProductFamilyHandle = "family",
            BaseUrl = "not a url",
        });

        Assert.True(result.Failed);
        Assert.DoesNotContain(result.Failures!, f => f.Contains("super-secret-value"));
    }

    [Theory]
    [InlineData("http://maxio.example.com")]
    [InlineData("ftp://localhost")]
    public void BaseUrl_MustBeHttps_UnlessLoopback(string baseUrl)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = "k",
            ProductFamilyHandle = "family",
            BaseUrl = baseUrl,
        });

        Assert.True(result.Failed);
    }

    [Fact]
    public void BaseUrl_Alone_IsEnoughToReachMaxio()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = "k",
            ProductFamilyHandle = "family",
            BaseUrl = "http://127.0.0.1:5999",
        });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void ResolvingTheBillingService_WithMissingSettings_Throws()
    {
        using var harness = new BillingHarness(settings: new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" });

        Assert.Throws<OptionsValidationException>(() => harness.Get<IOptions<MaxioSettings>>().Value);
    }

    [Fact]
    public async Task Requests_GoToTheSubdomainHost_ByDefault()
    {
        using var harness = new BillingHarness();
        string? host = null;
        harness.Maxio.Override = r => { host ??= r.RequestUri!.Host; return null; };
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        await billing.GetPlansAsync();

        Assert.Equal("test-site.chargify.com", host);
    }

    [Fact]
    public async Task Requests_UseBaseUrlVerbatim_WhenSet()
    {
        using var harness = new BillingHarness(settings: new Dictionary<string, string?> { ["Maxio:BaseUrl"] = "https://billing-proxy.example.test/maxio" });
        System.Uri? uri = null;
        harness.Maxio.Override = r => { uri ??= r.RequestUri; return null; };
        var (scope, billing) = harness.NewRequest();
        using var _ = scope;

        // The fake routes on the path, so the proxy prefix makes it answer 404: only the address matters here.
        await Assert.ThrowsAnyAsync<System.Exception>(() => billing.GetPlansAsync());

        Assert.Equal("billing-proxy.example.test", uri!.Host);
        Assert.StartsWith("/maxio/product_families/", uri.AbsolutePath);
    }

    [Fact]
    public async Task ClaimStore_RefusesASecondClaimForTheSameKey()
    {
        using var harness = new BillingHarness();
        var now = harness.Clock.GetUtcNow();

        var first = new ClaimStore(harness.NewDb());
        var second = new ClaimStore(harness.NewDb());

        Assert.True(await first.TryInsertAsync(new SubscriptionEnrollment("eshop:a", "plan", now), default));
        Assert.False(await second.TryInsertAsync(new SubscriptionEnrollment("eshop:a", "plan", now), default));
        Assert.True(await second.TryInsertAsync(new SubscriptionEnrollment("eshop:a", "other-plan", now), default));
        Assert.Equal(2, harness.NewDb().SubscriptionEnrollments.Count());
    }
}
