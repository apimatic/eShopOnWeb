using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Only the SDK's transport is replaced. API auth, JSON serialization, EF claims and error handling are real.
internal sealed class BillingStub : HttpMessageHandler
{
    public int Customers;
    public int Subscriptions;
    public string? CustomerReference;
    public string? SubscriptionReference;
    public JsonElement CustomerBody;
    public JsonElement SubscriptionBody;
    public bool CorruptSubscriptionReply;
    public bool CorruptCustomerLookup;
    public bool DropCustomerResponse;
    public bool DropSubscriptionResponse;
    public bool HideSubscription;
    public bool WrongOwner;
    public bool RepeatPage;
    public bool BlockCustomer;
    public bool BlockSubscription;
    public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HttpStatusCode? RejectSubscription;
    public HttpStatusCode? CustomerLookupError;
    public string State = "active";
    public string? Host;
    public string? Auth;

    private static object Product(string handle = "gold", string family = "test-family", string? archived = null) => new
    {
        name = "Gold", handle, price_in_cents = 1375, interval = 2, interval_unit = "month",
        require_credit_card = false, product_family = new { handle = family }, archived_at = archived
    };
    private object Customer => new { id = WrongOwner ? 33 : 42, reference = CustomerReference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 71, customer = Customer, product = Product(), reference = SubscriptionReference,
            currency = "CAD", state = State, current_period_ends_at = "2031-01-10T12:00:00-05:00",
            next_assessment_at = "2031-01-11T12:00:00-05:00"
        }
    };

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static HttpResponseMessage Error(HttpStatusCode status) => new(status)
    {
        Content = new StringContent("{\"errors\":[\"private provider detail\"]}", Encoding.UTF8, "application/json")
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Host = uri.Host;
        Auth = request.Headers.Authorization?.ToString();
        var query = QueryHelpers.ParseQuery(uri.Query);
        query.TryGetValue("reference", out var references);
        var reference = references.ToString();
        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/proxy/products.json"):
                if (query["page"] == "1" || RepeatPage)
                    return Json(Enumerable.Range(1, 199).Select(i => new { product = Product("other-" + i, "foreign") })
                        .Append(new { product = Product("old", archived: "2020-01-01T00:00:00Z") }));
                return query["page"] == "2" ? Json(new[] { new { product = Product() } }) : Json(Array.Empty<object>());
            case ("GET", "/proxy/customers/lookup.json"):
                if (CorruptCustomerLookup) return Json(new { customer = 12 });
                if (CustomerLookupError.HasValue) return Error(CustomerLookupError.Value);
                return reference == CustomerReference ? Json(new { customer = new { id = 42, reference } }) : Error(HttpStatusCode.NotFound);
            case ("POST", "/proxy/customers.json"):
                Interlocked.Increment(ref Customers);
                CustomerBody = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                if (BlockCustomer) await PauseAsync(ct);
                CustomerReference = CustomerBody.GetProperty("reference").GetString();
                if (DropCustomerResponse) throw new HttpRequestException("lost after commit");
                return Json(new { customer = Customer });
            case ("GET", "/proxy/subscriptions/lookup.json"):
                return reference == SubscriptionReference && !HideSubscription ? Json(Subscription) : Error(HttpStatusCode.NotFound);
            case ("GET", "/proxy/customers/42/subscriptions.json"):
                return Json(SubscriptionReference == null || HideSubscription ? Array.Empty<object>() : new[] { Subscription });
            case ("POST", "/proxy/subscriptions.json"):
                Interlocked.Increment(ref Subscriptions);
                SubscriptionBody = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                if (BlockSubscription) await PauseAsync(ct);
                if (RejectSubscription.HasValue) return Error(RejectSubscription.Value);
                SubscriptionReference = SubscriptionBody.GetProperty("reference").GetString();
                if (CorruptSubscriptionReply) return Json(new { subscription = false });
                if (DropSubscriptionResponse) throw new HttpRequestException("lost after commit");
                return Json(Subscription);
            default: throw new InvalidOperationException("Unexpected SDK method or path");
        }
    }

    private async Task PauseAsync(CancellationToken ct)
    {
        Started.TrySetResult();
        await Resume.Task.WaitAsync(ct);
    }
}
