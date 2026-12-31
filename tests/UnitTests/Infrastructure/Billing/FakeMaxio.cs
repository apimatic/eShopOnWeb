using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.TestSupport;

/// <summary>
/// In-memory stand-in for the Maxio operations the application calls, including the uniqueness of
/// customer and subscription references and the refusal of unpaid automatic signups.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public record Plan(string Handle, long PriceInCents, bool RequiresCard = false, bool Archived = false);
    public record Customer(int Id, string Reference, string Email);
    public record Subscription(int Id, int CustomerId, string PlanHandle, string Reference, string? CollectionMethod)
    {
        public string State { get; set; } = "active";
    }

    private readonly object _gate = new();
    private int _nextId = 100;

    public string FamilyHandle { get; init; } = "test-family";
    public bool RelationshipInvoicing { get; init; } = true;
    public List<Plan> Plans { get; } = new() { new("pro", 29900), new("basic", 2900) };
    public List<Customer> Customers { get; } = new();
    public List<Subscription> Subscriptions { get; } = new();
    public List<(HttpMethod Method, Uri Uri, string? Authorization)> Requests { get; } = new();

    /// <summary>Lets a test answer a request itself (return null to fall through).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>The next subscription is stored, but the caller never gets the response.</summary>
    public bool LoseNextSubscriptionResponse { get; set; }

    public static HttpResponseMessage Reply(HttpStatusCode status, object body) =>
        new(status) { Content = JsonContent.Create(body) };

    public static HttpResponseMessage Errors(params string[] errors) =>
        Reply(HttpStatusCode.UnprocessableEntity, new { errors });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        // Yield so that concurrent callers really interleave.
        await Task.Delay(5, cancellationToken);

        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Intercept?.Invoke(request) ?? Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var get = request.Method == HttpMethod.Get;
        var notFound = new HttpResponseMessage(HttpStatusCode.NotFound);

        if (get && path.EndsWith("/products.json"))
        {
            return path.Contains($"/product_families/handle:{FamilyHandle}/")
                ? Reply(HttpStatusCode.OK, Plans.Select(p => new { product = Product(p) }))
                : notFound;
        }

        if (get && path.EndsWith("/customers/lookup.json"))
        {
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1]);
            var found = Customers.FirstOrDefault(c => c.Reference == reference);
            return found is null ? notFound : Reply(HttpStatusCode.OK, new { customer = new { id = found.Id } });
        }

        if (!get && path.EndsWith("/customers.json"))
        {
            var input = body!["customer"]!;
            var reference = (string)input["reference"]!;
            if (Customers.Any(c => c.Reference == reference)) return Errors("Reference: must be unique - that value has been taken.");

            var customer = new Customer(_nextId++, reference, (string)input["email"]!);
            Customers.Add(customer);
            return Reply(HttpStatusCode.OK, new { customer = new { id = customer.Id } });
        }

        var list = Regex.Match(path, @"/customers/(\d+)/subscriptions\.json$");
        if (get && list.Success)
        {
            var id = int.Parse(list.Groups[1].Value);
            return Reply(HttpStatusCode.OK, Subscriptions.Where(s => s.CustomerId == id).Select(s => new { subscription = Dto(s) }));
        }

        if (!get && path.EndsWith("/subscriptions.json"))
        {
            var input = body!["subscription"]!;
            var reference = (string)input["reference"]!;
            var plan = Plans.Single(p => p.Handle == (string)input["product_handle"]!);
            var collection = (string?)input["payment_collection_method"];
            if (Subscriptions.Any(s => s.Reference == reference)) return Errors("Reference: must be unique - that value has been taken.");
            if (collection is null) return Errors($"No payment method was on file for the ${plan.PriceInCents / 100m} balance");

            var subscription = new Subscription(_nextId++, (int)input["customer_id"]!, plan.Handle, reference, collection);
            Subscriptions.Add(subscription);
            if (LoseNextSubscriptionResponse)
            {
                LoseNextSubscriptionResponse = false;
                throw new HttpRequestException("connection reset");
            }

            return Reply(HttpStatusCode.Created, new { subscription = Dto(subscription) });
        }

        if (get && path.EndsWith("/site.json"))
        {
            return Reply(HttpStatusCode.OK, new { site = new { relationship_invoicing_enabled = RelationshipInvoicing } });
        }

        return notFound;
    }

    private static object Product(Plan p) => new
    {
        name = p.Handle + " plan",
        handle = p.Handle,
        price_in_cents = p.PriceInCents,
        interval = 1,
        interval_unit = "month",
        require_credit_card = p.RequiresCard,
        archived_at = p.Archived ? "2020-01-01T00:00:00Z" : null
    };

    private object Dto(Subscription s) => new
    {
        id = s.Id,
        state = s.State,
        reference = s.Reference,
        product_price_in_cents = Plans.Single(p => p.Handle == s.PlanHandle).PriceInCents,
        currency = "USD",
        next_assessment_at = "2030-02-01T00:00:00Z",
        created_at = DateTimeOffset.UnixEpoch.AddSeconds(s.Id),
        product = Product(Plans.Single(p => p.Handle == s.PlanHandle))
    };
}
