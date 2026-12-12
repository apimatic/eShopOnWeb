using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioConfigurationAndStoreTest
{
    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, new MaxioSettings
        {
            ApiKey = "k", Subdomain = "ignored-site", ProductFamilyHandle = "f", BaseUrl = "https://billing-proxy.example.com/maxio",
        });

        Assert.AreEqual("https://billing-proxy.example.com/maxio", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("x", options.BasicAuth!.Password);
        Assert.AreEqual("k", options.BasicAuth.Username);
        Assert.IsFalse(options.Logging.LogRequestBody);
    }

    [TestMethod]
    public void BaseUrlIsDerivedFromTheSubdomainWhenNotOverridden()
    {
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, new MaxioSettings
        {
            ApiKey = "k", Subdomain = "my-site", ProductFamilyHandle = "f",
        });

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void ValidatorNamesEveryMissingKeyWithoutEchoingValues()
    {
        var validator = new MaxioSettingsValidator();

        var missing = validator.Validate(null, new MaxioSettings());
        Assert.IsTrue(missing.Failed);
        StringAssert.Contains(missing.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(missing.FailureMessage, "Maxio:ProductFamilyHandle");
        StringAssert.Contains(missing.FailureMessage, "Maxio:Subdomain");

        var plainHttp = validator.Validate(null, new MaxioSettings { ApiKey = "secret-value", ProductFamilyHandle = "f", BaseUrl = "http://example.com" });
        Assert.IsTrue(plainHttp.Failed);
        Assert.IsFalse(plainHttp.FailureMessage.Contains("secret-value"));

        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "s" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://h.example.com" }).Succeeded);
    }

    [TestMethod]
    public async Task SecondEnrollmentClaimIsRefusedByTheStore()
    {
        using var factory = new SubscriptionApiFactory();
        using var scopeA = factory.Services.CreateScope();
        using var scopeB = factory.Services.CreateScope();
        var storeA = scopeA.ServiceProvider.GetRequiredService<ISubscriptionEnrollmentStore>();
        var storeB = scopeB.ServiceProvider.GetRequiredService<ISubscriptionEnrollmentStore>();
        var user = $"store-{System.Guid.NewGuid():N}";

        var first = await storeA.TryClaimEnrollmentAsync(user, "eshop-pro");
        var second = await storeB.TryClaimEnrollmentAsync(user, "eshop-pro");

        Assert.IsNotNull(first);
        Assert.IsNull(second, "the primary key must refuse the second claim");
        Assert.IsNotNull(await storeB.TryClaimCustomerLinkAsync(user));
        Assert.IsNull(await storeA.TryClaimCustomerLinkAsync(user));
    }

    [TestMethod]
    public async Task StaleCopyCannotOverwriteOrReleaseAClaim()
    {
        using var factory = new SubscriptionApiFactory();
        using var scopeA = factory.Services.CreateScope();
        using var scopeB = factory.Services.CreateScope();
        var storeA = scopeA.ServiceProvider.GetRequiredService<ISubscriptionEnrollmentStore>();
        var storeB = scopeB.ServiceProvider.GetRequiredService<ISubscriptionEnrollmentStore>();
        var user = $"store-{System.Guid.NewGuid():N}";

        var claim = (await storeA.TryClaimEnrollmentAsync(user, "basic-plan"))!;
        var staleCopy = (await storeB.GetEnrollmentAsync(user, "basic-plan"))!;

        claim.MarkActive(42, System.DateTimeOffset.UtcNow);
        Assert.IsTrue(await storeA.TrySaveEnrollmentAsync(claim));

        Assert.IsFalse(await storeB.TryReleaseEnrollmentAsync(staleCopy), "a stale copy must not delete the updated claim");
        var current = await storeB.GetEnrollmentAsync(user, "basic-plan");
        Assert.AreEqual(EnrollmentStatus.Active, current!.Status);
    }
}
