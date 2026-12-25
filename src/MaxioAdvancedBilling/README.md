# Maxio Advanced Billing

[![Built with APIMatic][apimatic-badge]][apimatic-url] [![License: MIT][license-badge]][license-url]

The Maxio Advanced Billing SDK for .NET provides access to the Maxio Advanced Billing REST APIs from .NET applications.

> [!TIP]
> **Looking for a specific signature, model, enum, or error type?** This SDK ships a generated,
> machine-readable **[SDK map](sdk-map.md)** — a lookup index of the SDK's entire C# surface. Consult it
> **before** grepping or scanning the source tree; it answers most contract questions directly and,
> when a source file is genuinely needed, names the exact one to open. Details under [SDK map](#sdk-map).


Maxio Advanced Billing (formerly Chargify) provides an HTTP-based API that conforms to the principles of REST.
One of the many reasons to use Advanced Billing is the immense feature set and [client libraries](page:development-tools/client-libraries).
The Maxio API returns JSON responses as the primary and recommended format, but XML is also provided as a backwards compatible option for merchants who require it.

## Steps to make your first Maxio Advanced Billing API call

1. [Sign-up](https://app.chargify.com/signup/maxio-billing-sandbox) or [log-in](https://app.chargify.com/login.html) to your [test site](https://maxio.zendesk.com/hc/en-us/articles/24250712113165-Testing-Overview) account.
2. [Setup authentication](https://maxio.zendesk.com/hc/en-us/articles/24294819360525-API-Keys) credentials.
3. [Submit an API request and verify the response](page:development-tools/client-libraries#make-your-first-maxio-advanced-billing-api-request).
5. Test the Advanced Billing [integrations](https://www.maxio.com/integrations).

Next, you can explore [authentication methods](page:introduction/authentication), [basic concepts](page:introduction/basic-concepts/connected-sites) for interacting with Advanced Billing via the API, and the entire set of [application-based documentation](https://docs.maxio.com/hc/en-us) to aid in your discovery of the product.

### Request Example

The following example uses the curl command-line tool to make an API request.

**Request**

    curl -u <api_key>:x -H Accept:application/json -H Content-Type:application/json https://acme.chargify.com/subscriptions.json

---

## Installation

To add the .NET SDK to your project from NuGet:

```bash
dotnet add package Maxio.AdvancedBilling.Sdk
```

To build against the SDK source instead, add it as a project reference into your solution:

```bash
dotnet add reference <path-to-sdk>/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj
```

The project takes its build settings from the files around it, so reference it in place. Building from source needs the .NET 10 SDK (C# 14).

The package holds two builds. A .NET 10 or later application gets the `net10.0` build, which depends on `Microsoft.Bcl.AsyncInterfaces`, `Microsoft.Bcl.TimeProvider`, `Microsoft.Extensions.Http` and `Microsoft.Extensions.Logging.Abstractions`. Every other runtime gets the `netstandard2.0` build, among them .NET Framework 4.6.2 and later and .NET 8 and 9. Both builds have the same public API, and a library built against one build runs against the other: a .NET Standard 2.0 library that uses the SDK works in a .NET 10 application.

On .NET Framework:

- The SDK writes a number such as `99.99` as `99.99` in bodies, query values and headers. If you serialize an SDK model yourself, System.Text.Json writes 17 digits there (`99.989999999999995`). The value is the same; only the text is longer.

The assembly embeds its PDB, so stack traces carry SDK file and line numbers.

---

## Building from source

```bash
dotnet pack src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj -c Release
```

Release packs come from CI, where `CI=true` makes the build deterministic; to reproduce that locally add `-p:ContinuousIntegrationBuild=true`.

The generator never emits `Directory.Build.targets`, so a customer-owned one at the repo root is MSBuild's auto-imported customization seam. It imports after the props and the project body into every project under the root, so put SDK-only settings under `<PropertyGroup Condition="'$(MSBuildProjectName)' == 'MaxioAdvancedBilling'">`.

It overrides every property the SDK reads when targets run (package metadata, `Version`, `AssemblyVersion`, compiler warnings, package references, which under central package management use `VersionOverride`). It cannot change values the SDK derives earlier: `TargetFramework(s)`, `AssemblyName` and output paths stay generator settings; turning off `GenerateDocumentationFile` also needs `<DocumentationFile />`; a `ContinuousIntegrationBuild` set there also needs `<DeterministicSourcePaths>true</DeterministicSourcePaths>`.

The SDK's props files are a boundary: a parent repository's `Directory.Build.props` does not apply, while a parent `Directory.Build.targets` does.

APIMatic's delivery tools do not yet preserve `Directory.Build.targets` across regeneration — list it in `.codegenignore` when publishing to GitHub.

---

## Quick Start

### Dependency Injection

Register the client with `IServiceCollection` and resolve it from the container. Configure the client's behavior through [MaxioAdvancedBillingClientOptions](src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs).

```csharp
services.AddMaxioAdvancedBillingClient(options =>
{
    options.BasicAuth = new BasicAuthCredentials { Username = "YOUR_USERNAME", Password = "YOUR_PASSWORD" };
    options.Environment = ServerEnvironment.Us;
    // TODO: configure more client options here
});
```

`AddMaxioAdvancedBillingClient` registers the client as a singleton over its own **named** `IHttpClientFactory` client and returns that registration's `IHttpClientBuilder`. Chain any `IHttpClientBuilder` extension onto it to customize the SDK's transport — handlers, proxies, client certificates — without touching the `HttpClient` any other part of your application uses. The client keeps its handler for the process lifetime, so refresh pooled connections there if your API's DNS changes:

```csharp
services.AddMaxioAdvancedBillingClient(options =>
{
    // TODO: configure the client options as above
})
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });
```

The named client has no timeout of its own: `AddMaxioAdvancedBillingClient` sets its `HttpClient.Timeout` to `Timeout.InfiniteTimeSpan`, so `MaxioAdvancedBillingClientOptions.Timeout` is the only one. If you do want a transport timeout, chain `.ConfigureHttpClient(client => client.Timeout = …)` onto the returned builder.

> **Note:** the SDK applies its own retry policy. If you add a resilience handler such as `AddStandardResilienceHandler()`, disable the SDK's retries with `options.Retry = RetryOptions.Disabled()` so attempts don't multiply.

### Direct Instantiation

Create the client by passing an `HttpClient` you manage yourself. Configure the client's behavior through [MaxioAdvancedBillingClientOptions](src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs).

```csharp
var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
// TODO: configure more client options here
var options = new MaxioAdvancedBillingClientOptions
{
    BasicAuth = new BasicAuthCredentials { Username = "YOUR_USERNAME", Password = "YOUR_PASSWORD" },
    Environment = ServerEnvironment.Us,
};
var client = new MaxioAdvancedBillingClient(httpClient, options);
```

### First Call

Whichever way you created it, call an operation on the client and await it; with dependency injection, take `MaxioAdvancedBillingClient` as a constructor parameter. The [API reference](api-reference.md) has a sample for every operation.

```csharp
var response = await client.ApiExports.ListExportedInvoices(new ListExportedInvoicesRequest
{
    BatchId = "some example string",
    Page = 1,
});
// TODO: Handle 'response' of type IReadOnlyList<Invoice>
```

### Credentials, tokens and 401s

Every credential is an option on `MaxioAdvancedBillingClientOptions`. A static credential can also come from a provider that is asked on every request, so a rotated secret reaches the next call without rebuilding the client:

```csharp
var options = new MaxioAdvancedBillingClientOptions
{
    BasicAuthProvider = async ct => new BasicAuthCredentials
    {
        Username = "YOUR_USERNAME",
        Password = await vault.ReadAsync("api-password", ct),
    },
};
```

When a server answers `401 Unauthorized`:

- A call with a static credential (bearer token, API key, basic auth) is not retried; a provider, if you set one, is asked again on the next call, not on this one. A throwing operation raises `ApiException` with `StatusCode` 401; a result-returning `…AsResult` sibling hands it back as the result's `StatusCode`.

### Required and optional auth

An operation sends only the credentials its API declares. If a required credential is not configured, the call fails before anything is sent with an `AuthSchemeException` that names the scheme (`… requires the BasicAuth scheme, which is not configured.`). A credential that is set but blank is treated as configured and sent as-is: the SDK checks presence, never content.

### Credentials from environment variables

Any credential option left `null` is read from an environment variable when the client is constructed. The variable name is the SDK name and the option's name, each in upper snake case, plus the member name for multi-member credentials:

| Option | Environment variables |
| --- | --- |
| `BasicAuth` | `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME`, `MAXIO_ADVANCED_BILLING_BASIC_AUTH_PASSWORD` |
| logging | `MAXIO_ADVANCED_BILLING_LOG` = `info`, `debug` or `trace` (read only when no `ILoggerFactory` is set; `AddMaxioAdvancedBillingClient` always supplies the container's) |

Rules:

- A value set in code always wins over the environment, including the placeholder assignments in the Quick Start samples; delete the line for any credential you supply through an environment variable.
- A variable that is unset, empty or whitespace counts as not configured.
- A multi-member credential is used only when every required variable is set. If some are missing the option stays `null`; constructing the client never throws, and a call that requires that credential fails before anything is sent (see "Required and optional auth").
- Variables are read once, when the client is constructed. Changing them afterwards has no effect on an existing client.

Hosted applications that already use the .NET options pattern can bind the whole options object from `IConfiguration` instead, which picks up environment variables through the configuration provider (`MaxioAdvancedBilling__BasicAuth__Username`, and so on):

```csharp
services.AddMaxioAdvancedBillingClient(options => configuration.GetSection("MaxioAdvancedBilling").Bind(options));
```

Both paths coexist: a slot the bound configuration leaves `null` still falls back to its environment variable.

---

## Usage

For code examples and error responses, see [API Reference](api-reference.md).

## Enums

Every enum the spec declares is a sealed class with one `public static readonly` member per value (`ApplePayVault.BraintreeBlue`), a JSON converter, and a `Match` that makes handling exhaustive: one `on{Member}` arm per known value, then `otherwise`, which receives the raw wire value the server sent when it is one this SDK does not declare.

```csharp
var label = received.Match(onBraintreeBlue: () => "BraintreeBlue", otherwise: raw => $"undeclared ({raw})");
```

Prefer named arguments as above. The arms are positional, in the order the spec lists its values, and a regenerated SDK that adds or moves a value changes the `Match` signature: a positional call site compiled against the old shape either stops compiling or, if the assembly is not rebuilt, throws `MissingMethodException` at the first call, and a reordered value can rebind a positional argument to a different member without any diagnostic. Treat an added or moved enum value as a breaking change of that enum. Code that must survive regeneration untouched compares instead of matching: `received == ApplePayVault.BraintreeBlue` or `received.Is(rawValue)` against a raw wire value; neither reopens construction.

A value the SDK does not declare still round-trips: `IsKnownValue()` tells you whether it is one of the generated members, and sending the instance back echoes the server's own casing. You cannot construct an undeclared value yourself — there is no public factory — so a typo cannot compile; resolve a raw value with `ApplePayVault.TryGetKnownValue("braintree_blue", out var known)`.

A spec value whose name would collide with the enum's own name, with a member every enum inherits or generates (such as `Value`, `Match` or `IsKnownValue`), or with a member of `object` takes a `Member` suffix — a value `value` becomes `ValueMember` — and the other members keep their plain names.

## SDK map

This SDK ships a generated **SDK map** — [`sdk-map.md`](sdk-map.md) plus the [`map/`](map/) pages — a deterministic, lookup-oriented table of contents of the SDK's C# surface, generated by APIMatic alongside this SDK.

**Read it before scanning the source.** Whether you are an AI coding assistant or searching by hand, the map answers "what is the exact …" by lookup for every call-level contract, and for anything it does not carry it names the one file that does — so you never have to search the source tree:

- **[`sdk-map.md`](sdk-map.md)** — the index: client construction, servers/auth, the options/retry reference, the SDK-wide defaults the operation rows rely on, and link tables into [`map/`](map/).
- **[`map/operations/`](map/operations/)** — one page per controller: the exact C# signature, the return type, the error type with its typed `TryGet…` accessors, and pagination — plus, per operation, a **Type sources** table naming the file that declares every type that operation mentions.

Model shapes — record fields with their JSON wire names, enum member names and wire values, `OneOf`/`AnyOf` union variants — are **not** duplicated in the map. Take the path from the operation's Type sources table and read the declaring file; it is the single source of truth and cannot go stale against the code.

**Each operation row states what is specific to that operation.** The SDK-wide defaults are stated once in [`sdk-map.md`](sdk-map.md) — a throwing form and an `…AsResult` sibling per operation, no pagination, the four fixed `RawError` accessors, the `Production` server group — and a row appears only where its operation departs from one. A row silent on pagination is telling you that operation has none.

The **HTTP verb and route**, and the endpoint's **behavioural prose**, live on the operation itself, in the source file named at the top of its operations page. Read them there when something needs them — wiring a mock, reading a provider log, or settling a rule about what you must pass.

**Workflow:** look the fact up in the map → where the map leaves something ambiguous, open the **one** source file the row names → the compiler is the backstop (a name that isn't in the map won't build). Don't scan or grep the tree to find things — the map is the locator.

### Which one to reach for

The map and the [API Reference](api-reference.md) answer different questions, and the map is generated from this SDK's source so it stays in lockstep with the code it describes.

| Use | For |
| --- | --- |
| **[`sdk-map.md`](sdk-map.md) + [`map/`](map/)** | Traversing the SDK and working out its surface — locating the operation you need (this SDK exposes **268 operations**), its exact signature and request record, the shape and JSON wire names of the models it takes and returns, which error type it throws and how to read it, and the source file behind any of it. This is the index to consume the SDK from, and the one to reach for first. |
| **[`api-reference.md`](api-reference.md)** | Usage guidance for a single operation once you know which one you want — a runnable code sample, a link to its request record, and the error responses it can return. |

## Retries and Timeouts

The SDK retries a failed request itself, with backoff, and bounds every attempt with a timeout. Both are set on `MaxioAdvancedBillingClientOptions`:

| Option | Default | Meaning |
| --- | --- | --- |
| `Timeout` | 100 s | Time **each attempt** may take to receive the response, not the time for the whole call |
| `StreamReadTimeout` | 60 s | Longest wait between two events of a Server-Sent Events stream |
| `Retry.MaxRetries` | 3 | Retries after the first attempt |
| `Retry.Delay` | 1 s | Wait before the first retry |
| `Retry.BackoffFactor` | 2 | Each wait is the previous one multiplied by this; `1` keeps it constant |
| `Retry.MaxJitter` | 500 ms | Upper bound of the random time added to each wait |
| `Retry.StatusCodesToRetry` | 408, 425, 429, 500, 502, 503, 504 | The statuses that are retried |
| `Retry.IdempotentMethods` | `GET`, `HEAD`, `PUT`, `DELETE`, `OPTIONS` | The methods that are safe to repeat |

```csharp
var options = new MaxioAdvancedBillingClientOptions
{
    Timeout = TimeSpan.FromSeconds(30),
    Retry = new RetryOptions { MaxRetries = 5, Delay = TimeSpan.FromSeconds(2) },
};
```

What is retried:

- Only a status in `StatusCodesToRetry` is retried. With an empty list no status is retried.
- `408`, `425`, `429` and `503` are retried on every method, `POST` included. With these statuses the server says it did not process the request.
- Every other status in the list, a network failure and a timed-out attempt are retried only on a method in `IdempotentMethods`, because the server may already have acted. The SDK sends an `Idempotency-Key` header with every non-GET call, a fresh value per call unless the operation's request record carries that header; if your API honours it, add `HttpMethod.Post` and `HttpMethod.Patch` to `IdempotentMethods`.
- A request whose body cannot be sent twice (a file or stream upload) is never retried.

Before retry *n* the SDK waits `Delay × BackoffFactor^(n−1)` plus the jitter, and never more than one minute. When the response carries a `Retry-After` header with a positive value, the SDK waits that long instead, again capped at one minute.

`RetryOptions.Disabled()` turns retries off. A negative `MaxRetries`, `Delay` or `MaxJitter`, or a `BackoffFactor` below 1, throws `ArgumentOutOfRangeException` when the client is constructed.

Timeouts:

- `Timeout` applies to each attempt, so a call with three retries can take up to four timeouts plus the waits between them. A timed-out attempt on an idempotent method is retried; when no retry is left, the call throws `SdkTimeoutException`.
- The clock of an attempt starts when the request is sent and stops when the whole response has been received, body included. A response that stalls part-way is a timed-out attempt, and one that breaks off part-way is a network failure; both are retried like any other. Set `Timeout` long enough for the largest response you expect.
- A file download and a Server-Sent Events stream are handed to you while they arrive, so for them the clock stops when the response headers arrive; an error response is still received in full. After that, `StreamReadTimeout` bounds the wait for each event of a stream, and cancelling your `CancellationToken` ends the stream and releases its connection. A download's stream is yours to read, and no timeout applies to it: dispose the `BinaryContent` to abandon a read that hangs.
- Getting a credential (an OAuth2 token request, a credential provider) and your hooks run outside that window. They are not timed, so a slow provider or hook is never reported as a timeout. Pass a `CancellationToken` to the call if one of them can hang.
- `Timeout.InfiniteTimeSpan` removes the limit, for `Timeout` and for `StreamReadTimeout`. Zero or a negative value throws `ArgumentOutOfRangeException` when the client is constructed.
- The `HttpClient.Timeout` of a client you construct yourself still applies and cuts an attempt short when it is the shorter of the two, so set it to `Timeout.InfiniteTimeSpan` as the Quick Start does; `AddMaxioAdvancedBillingClient` does that for its own client. When it does elapse, it is reported as `SdkTimeoutException` and the attempt is retried like any other timeout.
- A timeout set on the handler, such as `SocketsHttpHandler.ConnectTimeout`, is reported as `SdkConnectionException` and retried like any other network failure when `HttpClient.Timeout` is infinite. Under a finite `HttpClient.Timeout` the runtime does not tell the two apart, so it is reported as `SdkTimeoutException` naming `HttpClient.Timeout`.

### Per-request options

Every operation takes an optional `RequestOptions`, after its request record when it has one. It changes these settings for that one call:

| Property | Effect on the call |
| --- | --- |
| `Timeout` | Replaces `MaxioAdvancedBillingClientOptions.Timeout` for each attempt |
| `MaxRetries` | Replaces `Retry.MaxRetries` |
| `Headers` | Adds or replaces request headers; a `null` value removes a header |
| `LogLevel` | Sets the level of the SDK's log lines for this call, in place of the client's header and body switches: a higher level suppresses lines, `Debug` adds the headers and `Trace` adds the request body, even when the client's `Logging` options leave them off |
| `Hooks` | Hooks that run after the client-wide ones |

```csharp
using MaxioAdvancedBilling.Core;

var requestOptions = new RequestOptions { Timeout = TimeSpan.FromSeconds(10), MaxRetries = 0 };
```

- Pass it as the `requestOptions` argument. A property left `null` uses the client's value.
- `MaxRetries` may be higher than the client's value and works on a client built with `RetryOptions.Disabled()`. It never makes an upload that cannot be sent twice retry.
- `Timeout` is per attempt, like the client's, and `Timeout.InfiniteTimeSpan` removes the limit for the call. A value longer than the `HttpClient.Timeout` of a client you constructed yourself is still cut by that client.
- A zero or negative `Timeout`, or a negative `MaxRetries`, throws `ArgumentOutOfRangeException` from the call, before anything is sent.
- On a paginated operation the options apply to every page request.

### Observing retries

The SDK logs each retry as a warning before the wait starts, as event 1006 (`HttpRetrying`):

```text
HTTP GET … retrying in 00:00:01.2140000 (retry 1/3): 503 ServiceUnavailable
```

- The entry carries `Method`, `Url`, `Delay`, `Retry`, `MaxRetries` and `Reason` as structured values. `Reason` is the status, or the exception type for a network failure or a timeout (`SdkConnectionException`, `SdkTimeoutException`), in which case the exception is attached to the entry.
- Hooks run for every attempt, so `SdkHook.OnRequest` sees each request that is sent again and `SdkHook.OnResponse` each response that led to a retry.
- There is no retry callback: `RetryOptions` holds only settings.

---

## Error Handling

Operations throw when the server answers with an error status. Each also comes in a result-returning form — an `…AsResult` sibling — which hands you the same error as a value instead of throwing it. `TError` is the operation's error type from the spec — `RawError` (the status code plus the raw body) when the spec declares none.

```csharp
using MaxioAdvancedBilling.Core.Exceptions;   // the exception family
using MaxioAdvancedBilling.Errors;            // generated error types such as ExportInvoicesError

try
{
    var response = await client.ApiExports.ExportInvoices();
}
catch (ApiException<ExportInvoicesError> ex)
{
    // "POST <server>/api_exports/invoices.json returned 404 (NotFound)."
    Console.Error.WriteLine(ex.Message);
    if (ex.Error.TryGetNoContent(out var noContentValue))
    {
        // TODO: handle 'noContentValue' of type RawError
    }
}

var result = await client.ApiExports.ExportInvoicesAsResult();
var outcome =
    result.Match(
        onSuccess: _ => "succeeded",
        onFailure: error => error.Match(
            onNoContent: noContentValue => "TODO: handle 'noContentValue' of type RawError",
            onSingleErrorResponseModel: singleErrorResponseModelValue => "TODO: handle 'singleErrorResponseModelValue' of type SingleErrorResponseModel",
            otherwise: raw => $"undeclared {(int)raw.StatusCode}: {raw.ReadAsString()}"));
```

`Match` on an error type is exhaustive: one `on{Arm}` arm per body the operation declares, each receiving the parsed body, and a last `otherwise` arm that receives the `RawError` (status code plus raw body) of a status the operation does not declare, such as a gateway's 502. An arm is a body, not a status: statuses that share a body share an arm, and the status itself is on `result.StatusCode` or `ex.StatusCode`. `TryGet{Arm}` reads one arm when that is all you need, as in the `catch` above; `TryGetRawError` is the accessor behind `otherwise`.

Prefer named arguments, as with enums and unions: the arms are positional, in the order of their names, and a regenerated SDK whose operation gains or loses an error body changes the `Match` signature — a positional call site stops compiling or, if the assembly is not rebuilt, throws `MissingMethodException` at the first call. Treat an added or removed error body as a breaking change of that error type. A status added for a body the operation already declares changes nothing. Code that must survive regeneration untouched uses the `TryGet{Arm}` accessors instead.

Everything the SDK raises for a call derives from `SdkException`, which carries the failed call's `Method` and `RequestUri`. Every message starts with that call, and the underlying cause is always `InnerException`.

| Exception | When | Extra members |
| --- | --- | --- |
| `ApiException<TError>` | The server answered with an error status | `Error`, plus `StatusCode`, `Headers` and `ContentType` from `ApiException` |
| `ResponseDeserializationException` | A response body did not match the type the spec declares | `TargetType`, plus the `ApiException` members |
| `SdkConnectionException` | The request could not be sent, or the connection failed before the whole response was received |  |
| `SdkTimeoutException` | An attempt, the transport, or a Server-Sent Events stream went silent (derives from `SdkConnectionException`) | `Timeout` |
| `AuthSchemeException` | A required credential is not configured, a provider returned nothing, or a credential could not be applied — for example the OAuth2 token endpoint refused it or did not answer | `SchemeFailures` |

Catch from specific to general: `ApiException` means the server answered, `SdkConnectionException` means it did not, and `SdkException` is everything the SDK raises. Your own cancellation surfaces as the usual `OperationCanceledException`, never wrapped. The result-returning methods still throw for everything except an error status. They also throw `ResponseDeserializationException` for an error status whose body does not match its declared type.

---

## Best Practices

> [!TIP]
> Use a **single `MaxioAdvancedBillingClient` instance** for the lifetime of your application and
> reuse it across all requests. Creating a new instance per request might exhaust the
> connection pool.

> [!TIP]
> Let the SDK own timeouts. `MaxioAdvancedBillingClientOptions.Timeout` bounds **each attempt** (default 100 s),
> and a timed-out attempt is retried under the retry policy before it surfaces as
> `SdkTimeoutException`. When you construct the `HttpClient` yourself, set its `Timeout` to
> `Timeout.InfiniteTimeSpan` (or comfortably above the SDK's) so the transport does not race the
> SDK; `AddMaxioAdvancedBillingClient` does that for its own client. See
> [Retries and Timeouts](#retries-and-timeouts).

> [!TIP]
> The SDK reads time only through `MaxioAdvancedBillingClientOptions.TimeProvider` (default
> `TimeProvider.System`): retry backoff, `Retry-After`, the SSE idle timeout, OAuth2 token
> expiry and the logged request durations all follow it. Under `AddMaxioAdvancedBillingClient` a
> `TimeProvider` registered in the container is picked up automatically, and setting the
> option explicitly wins. To fake time in your own tests use a provider that implements
> timers, such as `FakeTimeProvider` from `Microsoft.Extensions.TimeProvider.Testing`, so
> retries and idle timeouts advance with it.

## License

This SDK is distributed under the [MIT License](https://licenses.nuget.org/MIT).

---

## Support

Refer to the [API reference](api-reference.md) for detailed information on available operations with code samples.

For further assistance, please contact support at support@maxio.com.

---

[license-url]: https://licenses.nuget.org/MIT
[license-badge]: https://img.shields.io/badge/License-MIT-blue.svg
[apimatic-url]: https://www.apimatic.io
[apimatic-badge]: https://img.shields.io/badge/Built%20with-APIMatic-blue.svg
