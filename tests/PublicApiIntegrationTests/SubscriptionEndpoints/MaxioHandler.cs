using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Only in-memory HTTP traffic. Shapes follow maxio-spec/maxio/openapi.yaml.
internal sealed class MaxioHandler : HttpMessageHandler
{
    private readonly List<Func<object>> _subscriptions = new();
    private string? _reference;
    public int CustomerWrites;
    public int SubscriptionWrites;
    public bool LoseSignupResponse { get; set; }
    public bool RejectSignup { get; set; }
    public bool CustomerRace { get; set; }
    public bool WrongCustomer { get; set; }
    public bool FirstCanceled { get; set; }
    public bool IncompleteHistory { get; set; }
    public bool Paginate { get; set; }
    public bool RelationshipInvoicing { get; set; } = true;
    public HttpStatusCode? SiteError { get; set; }
    public string? CollectionMethod { get; private set; }
    public string? Email { get; private set; }
    public string? SubscriptionReference { get; private set; }
    public Uri? LastUri { get; private set; }

    private object Customer => new { id = WrongCustomer ? 987 : 123, reference = _reference };

    private static object Product(string handle, string family = "membership", bool card = false,
        string? archived = null) => new
    {
        name = "Membership",
        handle,
        price_in_cents = 1200,
        interval = 1,
        interval_unit = "month",
        product_family = new { handle = family },
        require_credit_card = card,
        archived_at = archived
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        LastUri = request.RequestUri!;
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("fake-key:x")),
            request.Headers.Authorization?.ToString());
        Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
        var path = LastUri.PathAndQuery;
        Assert.IsTrue(path.StartsWith("/prefix/", StringComparison.Ordinal));
        path = path["/prefix/".Length..];

        if (request.Method == HttpMethod.Get)
        {
            switch (path)
            {
                case "site.json":
                    if (SiteError.HasValue)
                        return Json(new { errors = new[] { "private billing message" } }, SiteError.Value);
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = RelationshipInvoicing } });
                case "product_families/handle:membership/products.json?page=1&per_page=200&include_archived=false":
                    if (Paginate)
                        return Json(Enumerable.Range(1, 200).Select(i => new { product = Product("plan-" + i) }));
                    return Json(new[]
                    {
                        new { product = Product("monthly") }, new { product = Product("other", "foreign") },
                        new { product = Product("requires-card", card: true) },
                        new { product = Product("retired", archived: "2021-03-05T12:00:00Z") }
                    });
                case "product_families/handle:membership/products.json?page=2&per_page=200&include_archived=false":
                    return Json(new[] { new { product = Product("last") } });
                case "customers/123/subscriptions.json":
                    if (IncompleteHistory) return Json(new[] { new { subscription = new { id = 501 } } });
                    return Json(_subscriptions.Select(read => read()));
                default:
                    Assert.IsTrue(path.StartsWith("customers/lookup.json?reference=eshop-", StringComparison.Ordinal));
                    return path == "customers/lookup.json?reference=" + _reference
                        ? Json(new { customer = new { id = 123, reference = _reference } })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        Assert.AreEqual(HttpMethod.Post, request.Method);
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        if (path == "customers.json")
        {
            Interlocked.Increment(ref CustomerWrites);
            await Task.Delay(30, ct);
            var customer = body.GetProperty("customer");
            _reference = customer.GetProperty("reference").GetString();
            Email = customer.GetProperty("email").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
            if (CustomerRace)
                return Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity);
            return Json(new { customer = Customer });
        }

        Assert.AreEqual("subscriptions.json", path);
        Interlocked.Increment(ref SubscriptionWrites);
        var input = body.GetProperty("subscription");
        Assert.AreEqual(123, input.GetProperty("customer_id").GetInt32());
        SubscriptionReference = input.GetProperty("reference").GetString();
        CollectionMethod = input.GetProperty("payment_collection_method").GetString();
        if (RejectSignup)
            return Json(new { errors = new[] { "private billing message" } }, HttpStatusCode.UnprocessableEntity);

        var id = 500 + SubscriptionWrites;
        object ReadSubscription() => new
        {
            subscription = new
            {
                id,
                customer = Customer,
                product = Product(input.GetProperty("product_handle").GetString()!),
                product_price_in_cents = 1099,
                currency = "CAD",
                state = FirstCanceled && id == 501 ? "canceled" : "active",
                next_assessment_at = "2028-06-04T11:20:00-04:00"
            }
        };
        _subscriptions.Add(ReadSubscription);
        if (LoseSignupResponse) throw new HttpRequestException("lost response");
        return Json(ReadSubscription(), HttpStatusCode.Created);
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
