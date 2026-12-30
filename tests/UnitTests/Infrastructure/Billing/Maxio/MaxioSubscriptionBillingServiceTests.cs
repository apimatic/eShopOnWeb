using System.Net;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private static FakeMaxio Catalog() => new FakeMaxio().WithPlans(("eshop-pro", 29900), ("basic-plan", 2900));

    [Fact]
    public async Task GetPlans_ReadsTheConfiguredFamilyAndSkipsArchivedProducts()
    {
        var maxio = Catalog();
        maxio.Products[1]["archived_at"] = DateTimeOffset.UtcNow.ToString("O");

        var catalog = await maxio.CreateService().GetPlansAsync();

        Assert.False(catalog.Truncated);
        var plan = Assert.Single(catalog.Plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Contains(maxio.Requests, r => r.Path == "/product_families/handle%3Afamily/products.json");
    }

    [Fact]
    public async Task GetPlans_ReportsTruncationWhenThePageCapIsHit()
    {
        var maxio = new FakeMaxio();
        var count = Microsoft.eShopWeb.Infrastructure.Billing.Maxio.MaxioSubscriptionBillingService.PlanPageSize
                    * Microsoft.eShopWeb.Infrastructure.Billing.Maxio.MaxioSubscriptionBillingService.MaxPlanPages + 1;
        maxio.WithPlans(Enumerable.Range(0, count).Select(i => ($"plan-{i}", 100L)).ToArray());

        var catalog = await maxio.CreateService().GetPlansAsync();

        Assert.True(catalog.Truncated);
        Assert.Equal(count - 1, catalog.Plans.Count);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndAnInvoiceBilledSubscription()
    {
        var maxio = Catalog();

        var subscription = await maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal("active", subscription.State);
        Assert.True(subscription.IsActive);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.NotNull(subscription.NextBillingAt);

        var customer = Assert.Single(maxio.Customers);
        Assert.StartsWith("eshop-", (string?)customer["reference"]);
        Assert.Equal("demouser@microsoft.com", (string?)customer["email"]);
        var created = Assert.Single(maxio.Subscriptions);
        Assert.Equal("remittance", (string?)created["payment_collection_method"]);
        Assert.Equal($"{customer["reference"]}:eshop-pro:1", (string?)created["reference"]);
    }

    [Fact]
    public async Task Subscribe_UsesInvoiceCollectionOnStatementBasedSites()
    {
        var maxio = Catalog();
        maxio.RelationshipInvoicing = false;

        await maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        Assert.Equal("invoice", (string?)Assert.Single(maxio.Subscriptions)["payment_collection_method"]);
    }

    [Fact]
    public async Task Subscribe_ConcurrentAndRepeatedRequestsCreateOneCustomerAndOneSubscription()
    {
        var maxio = Catalog();
        maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(100);
        var service = maxio.CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro")));
        var again = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        Assert.Single(maxio.Customers);
        Assert.Single(maxio.Subscriptions);
        Assert.All(results, r => Assert.Equal(again.Id, r.Id));
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task Subscribe_ConvergesWhenTheConnectionDropsAfterMaxioActed()
    {
        var maxio = Catalog();
        var dropped = false;
        maxio.AfterAct = (request, response) =>
        {
            if (!dropped && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                dropped = true;
                throw new HttpRequestException("connection reset");
            }
            return response;
        };

        var subscription = await maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        Assert.True(dropped);
        Assert.Equal((int?)Assert.Single(maxio.Subscriptions)["id"], subscription.Id);
        Assert.Equal(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ConnectionFailureBeforeMaxioActedIsAnUnknownOutcome()
    {
        var maxio = Catalog();
        maxio.AfterAct = (request, response) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                maxio.Subscriptions.Clear();   // the write never landed
                throw new HttpRequestException("connection reset");
            }
            return response;
        };

        var ex = await Assert.ThrowsAsync<BillingException>(() => maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro"));

        Assert.Equal(BillingErrorKind.OutcomeUnknown, ex.Kind);
    }

    [Fact]
    public async Task Subscribe_AfterCancelCreatesANewSubscriptionWithTheNextReference()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var first = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");
        await service.CancelAsync(FakeMaxio.Shopper(), first.Id);

        var second = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        Assert.NotEqual(first.Id, second.Id);
        Assert.EndsWith(":eshop-pro:2", (string?)maxio.Subscriptions[1]["reference"]);
    }

    [Fact]
    public async Task Subscribe_RejectsAPlanThatIsNotOnOfferWithoutWritingAnything()
    {
        var maxio = Catalog();

        var ex = await Assert.ThrowsAsync<BillingException>(() => maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "not-a-plan"));

        Assert.Equal(BillingErrorKind.InvalidRequest, ex.Kind);
        Assert.Empty(maxio.Customers);
        Assert.Equal(0, maxio.Count(HttpMethod.Post, "/"));
    }

    [Fact]
    public async Task Subscribe_SurfacesMaxioValidationErrorsAsRejected()
    {
        var maxio = Catalog();
        maxio.AfterAct = (request, response) =>
        {
            if (request.Method != HttpMethod.Post || request.RequestUri!.AbsolutePath != "/subscriptions.json")
                return response;
            maxio.Subscriptions.Clear();   // Maxio refused: nothing was created
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"errors":["No payment method was on file"]}""", System.Text.Encoding.UTF8, "application/json"),
            };
        };

        var ex = await Assert.ThrowsAsync<BillingException>(() => maxio.CreateService().SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro"));

        Assert.Equal(BillingErrorKind.Rejected, ex.Kind);
        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("No payment method was on file", ex.Details);
    }

    [Fact]
    public async Task MaxioRejectingOurCredentialsIsUnavailableNotTheCallersFault()
    {
        var maxio = Catalog();
        maxio.AfterAct = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(string.Empty) };

        var ex = await Assert.ThrowsAsync<BillingException>(() => maxio.CreateService().GetPlansAsync());

        Assert.Equal(BillingErrorKind.Unavailable, ex.Kind);
        Assert.DoesNotContain("unit-test-key", ex.Message);
    }

    [Fact]
    public async Task GetSubscriptions_NeverCreatesACustomer()
    {
        var maxio = Catalog();

        var subscriptions = await maxio.CreateService().GetSubscriptionsAsync(FakeMaxio.Shopper());

        Assert.Empty(subscriptions);
        Assert.Empty(maxio.Customers);
    }

    [Fact]
    public async Task SwitchPlan_MovesTheSubscriptionAndIsIdempotent()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var subscribed = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        var switched = await Task.WhenAll(
            service.SwitchPlanAsync(FakeMaxio.Shopper(), subscribed.Id, "basic-plan"),
            service.SwitchPlanAsync(FakeMaxio.Shopper(), subscribed.Id, "basic-plan"));
        var again = await service.SwitchPlanAsync(FakeMaxio.Shopper(), subscribed.Id, "basic-plan");

        Assert.All(switched.Append(again), s => Assert.Equal("basic-plan", s.PlanHandle));
        Assert.Equal(2900, again.PriceInCents);
        Assert.Equal(1, maxio.Count(HttpMethod.Put, $"/subscriptions/{subscribed.Id}.json"));
    }

    [Fact]
    public async Task SwitchPlan_ServerErrorAfterMaxioActedIsSettledByReadingBack()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var subscribed = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");
        maxio.AfterAct = (request, response) => request.Method == HttpMethod.Put
            ? throw new HttpRequestException("connection reset")
            : response;

        var switched = await service.SwitchPlanAsync(FakeMaxio.Shopper(), subscribed.Id, "basic-plan");

        Assert.Equal("basic-plan", switched.PlanHandle);
        Assert.Equal(1, maxio.Count(HttpMethod.Put, "/subscriptions/"));   // never blindly resent
    }

    [Fact]
    public async Task SwitchPlan_AnotherShoppersSubscriptionIsNotFound()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var theirs = await service.SubscribeAsync(FakeMaxio.Shopper("someone.else@microsoft.com"), "eshop-pro");
        await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        var ex = await Assert.ThrowsAsync<BillingException>(() => service.SwitchPlanAsync(FakeMaxio.Shopper(), theirs.Id, "basic-plan"));

        Assert.Equal(BillingErrorKind.NotFound, ex.Kind);
        Assert.Equal(0, maxio.Count(HttpMethod.Put, "/subscriptions/"));
    }

    [Fact]
    public async Task SwitchPlan_ACanceledSubscriptionIsAConflict()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var subscribed = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");
        await service.CancelAsync(FakeMaxio.Shopper(), subscribed.Id);

        var ex = await Assert.ThrowsAsync<BillingException>(() => service.SwitchPlanAsync(FakeMaxio.Shopper(), subscribed.Id, "basic-plan"));

        Assert.Equal(BillingErrorKind.Conflict, ex.Kind);
    }

    [Fact]
    public async Task Cancel_EndsTheSubscriptionAndRepeatsSucceedWithoutASecondCancel()
    {
        var maxio = Catalog();
        var service = maxio.CreateService();
        var subscribed = await service.SubscribeAsync(FakeMaxio.Shopper(), "eshop-pro");

        var canceled = await Task.WhenAll(
            service.CancelAsync(FakeMaxio.Shopper(), subscribed.Id),
            service.CancelAsync(FakeMaxio.Shopper(), subscribed.Id));
        var again = await service.CancelAsync(FakeMaxio.Shopper(), subscribed.Id);

        Assert.All(canceled.Append(again), s =>
        {
            Assert.Equal("canceled", s.State);
            Assert.False(s.IsActive);
            Assert.Null(s.NextBillingAt);
        });
        Assert.Equal(1, maxio.Count(HttpMethod.Delete, "/subscriptions/"));
    }

    [Fact]
    public void CustomerReference_IsStableCaseInsensitiveAndCarriesNoPersonalData()
    {
        var a = Microsoft.eShopWeb.Infrastructure.Billing.Maxio.MaxioSubscriptionBillingService.CustomerReferenceFor(FakeMaxio.Shopper("DemoUser@Microsoft.com"));
        var b = Microsoft.eShopWeb.Infrastructure.Billing.Maxio.MaxioSubscriptionBillingService.CustomerReferenceFor(FakeMaxio.Shopper("demouser@microsoft.com"));

        Assert.Equal(a, b);
        Assert.DoesNotContain("demouser", a);
        Assert.Matches("^eshop-[0-9a-f]{32}$", a);
    }
}
