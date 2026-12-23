using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Site = """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""";
    private const string Subscription = """
        {"subscription":{"id":5,"state":"active","reference":"r-1","currency":"EUR","product_price_in_cents":2900,
         "next_assessment_at":"2027-01-23T05:00:00+05:00","cancel_at_end_of_period":false,
         "product":{"id":1,"name":"Gold","handle":"gold","price_in_cents":3500,"interval":1,"interval_unit":"month"}}}
        """;

    private readonly FakeMaxio _maxio = new();
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-key",
        ["Maxio:Subdomain"] = "acme",
        ["Maxio:ProductFamilyHandle"] = "plans"
    };

    private IBillingGateway CreateGateway()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
        services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        return services.BuildServiceProvider().GetRequiredService<IBillingGateway>();
    }

    private static string Product(string handle, string extra = "")
        => $$$"""{"product":{"id":1,"name":"{{{handle}}}","handle":"{{{handle}}}","price_in_cents":100,"interval":1,"interval_unit":"month"{{{extra}}} }}""";

    [Fact]
    public async Task ListsAllPagesOfTheConfiguredFamily()
    {
        _maxio.On("/site.json", Site);
        _maxio.On("/product_families/handle:plans/products.json?page=1&per_page=200",
            $"[{string.Join(',', Enumerable.Range(0, 200).Select(i => Product($"p{i}")))}]");
        _maxio.On("/product_families/handle:plans/products.json?page=2&per_page=200",
            $"[{Product("last", ",\"require_credit_card\":true")},{Product("old", ",\"archived_at\":\"2026-01-01T00:00:00Z\"")}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        var last = Assert.Single(plans, p => p.Handle == "last");
        Assert.True(last.RequiresPaymentMethod);
        Assert.Equal("EUR", last.Currency);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/site.json")]
    [InlineData("", "https://acme.chargify.com/site.json")]
    [InlineData("http://localhost:1234", "http://localhost:1234/site.json")]
    [InlineData("https://proxy.example/maxio/v1/", "https://proxy.example/maxio/v1/site.json")]
    public async Task HonorsBaseUrlOverrideAndAuthenticates(string? baseUrl, string expected)
    {
        _settings["Maxio:BaseUrl"] = baseUrl;
        _maxio.On("/products.json", "[]").On("/site.json", Site);

        await CreateGateway().ListPlansAsync();

        Assert.Contains(expected, _maxio.Requests.Select(r => r.Url));
        var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X"));
        Assert.All(_maxio.Requests, r => Assert.Equal(expectedAuth, r.Authorization));
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesSubscriptionThatIsInvoiced(bool relationshipInvoicing, string expectedMethod)
    {
        _maxio.On("/site.json", Site.Replace("true", relationshipInvoicing ? "true" : "false"));
        _maxio.On("/subscriptions.json", Subscription, HttpStatusCode.Created);

        var created = await CreateGateway().CreateSubscriptionAsync(9, "gold", "r-1");

        var body = Assert.Single(_maxio.Requests, r => r.Method == HttpMethod.Post).Body!;
        Assert.Contains("\"customer_id\":9", body);
        Assert.Contains("\"product_handle\":\"gold\"", body);
        Assert.Contains("\"reference\":\"r-1\"", body);
        Assert.Contains($"\"payment_collection_method\":\"{expectedMethod}\"", body);
        Assert.Contains("\"uniqueness_token\":", body);

        Assert.Equal(2900, created.PriceInCents); // the subscribed price, not the current list price
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero), created.NextBillingAt);
    }

    [Theory]
    [InlineData("\"state\":\"active\"", "\"state\":\"canceled\"")]
    [InlineData("\"cancel_at_end_of_period\":false", "\"cancel_at_end_of_period\":true")]
    public async Task ReportsNoNextBillingDateWhenItWillNotBillAgain(string from, string to)
    {
        _maxio.On("/subscriptions/lookup.json", Subscription.Replace(from, to));

        Assert.Null((await CreateGateway().FindSubscriptionAsync("r-1"))!.NextBillingAt);
    }

    [Fact]
    public async Task TreatsMissingRecordsAsNull()
    {
        var gateway = CreateGateway();

        Assert.Null(await gateway.FindCustomerAsync("nobody"));
        Assert.Null(await gateway.FindSubscriptionAsync("nothing"));
    }

    [Fact]
    public async Task RetriesReadsButNotWrites()
    {
        _maxio.On("/customers", "", HttpStatusCode.BadGateway);
        var gateway = CreateGateway();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.FindCustomerAsync("r"));
        Assert.Equal(3, _maxio.Requests.Count);

        _maxio.Requests.Clear();
        await Assert.ThrowsAsync<BillingUnavailableException>(() => gateway.CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "c@d.e")));
        Assert.Single(_maxio.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, typeof(BillingRejectedException))]
    [InlineData(HttpStatusCode.Conflict, typeof(BillingRejectedException))]
    [InlineData(HttpStatusCode.Unauthorized, typeof(BillingConfigurationException))]
    [InlineData(HttpStatusCode.TooManyRequests, typeof(BillingUnavailableException))]
    public async Task ClassifiesFailedWrites(HttpStatusCode status, Type expected)
    {
        _maxio.On("/customers.json", """{"errors":["secret detail"]}""", status);

        var exception = await Assert.ThrowsAnyAsync<BillingException>(
            () => CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "c@d.e")));

        Assert.IsType(expected, exception);
        Assert.DoesNotContain("secret detail", exception.Message);
        if (status == HttpStatusCode.TooManyRequests)
        {
            Assert.NotNull(((BillingUnavailableException)exception).RetryAfter);
        }
    }

    [Theory]
    [InlineData("Maxio:ApiKey", "")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:Subdomain", "")]
    [InlineData("Maxio:Subdomain", "evil.example/")]
    [InlineData("Maxio:BaseUrl", "not-a-url")]
    public async Task RefusesToRunMisconfigured(string key, string value)
    {
        _settings[key] = value;

        await Assert.ThrowsAsync<BillingConfigurationException>(() => CreateGateway().ListPlansAsync());
        Assert.Empty(_maxio.Requests);
    }

    private record RecordedRequest(HttpMethod Method, string Url, string? Authorization, string? Body);

    /// <summary>Answers with the first registered route the URL contains, otherwise 404.</summary>
    private class FakeMaxio : HttpMessageHandler
    {
        private readonly List<(string UrlPart, string Body, HttpStatusCode Status)> _routes = new();

        public List<RecordedRequest> Requests { get; } = new();

        public FakeMaxio On(string urlPart, string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _routes.Add((urlPart, body, status));
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, url, request.Headers.Authorization?.ToString(), body));

            var route = _routes.FirstOrDefault(r => url.Contains(r.UrlPart));
            return new HttpResponseMessage(route.UrlPart is null ? HttpStatusCode.NotFound : route.Status)
            {
                RequestMessage = request,
                Content = new StringContent(route.Body ?? " ", Encoding.UTF8, "application/json")
            };
        }
    }
}
