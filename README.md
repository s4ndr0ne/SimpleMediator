# SimpleMediator
A lightweight implementation of the mediator pattern for .NET, built on Microsoft.Extensions.DependencyInjection.

SimpleMediator focuses on predictable behaviour rather than raw speed: correct DI scope handling, explicit failure contracts, and fail-fast validation. Dispatch overhead is small; handlers and pipeline services are resolved through DI on every call, see [What the performance actually consists of](#what-the-performance-actually-consists-of). An optional source generator makes the composition root reflection-free for trimming and Native AOT, see [AOT & Trimming](#aot--trimming).

[![.NET](https://github.com/s4ndr0ne/SimpleMediator/actions/workflows/dotnet.yml/badge.svg)](https://github.com/s4ndr0ne/SimpleMediator/actions/workflows/dotnet.yml)
[![GitHub](https://img.shields.io/badge/GitHub-s4ndr0ne%2FSimpleMediator-181717?logo=github)](https://github.com/s4ndr0ne/SimpleMediator)
[![NuGet](https://img.shields.io/nuget/v/s4ndr0ne.SimpleMediator?logo=nuget)](https://www.nuget.org/packages/s4ndr0ne.SimpleMediator)
[![NuGet Source Generator](https://img.shields.io/nuget/v/s4ndr0ne.SimpleMediator.SourceGenerator?logo=nuget&label=NuGet%20Source%20Generator)](https://www.nuget.org/packages/s4ndr0ne.SimpleMediator.SourceGenerator)
[![NuGet Downloads](https://img.shields.io/nuget/dt/s4ndr0ne.SimpleMediator?logo=nuget)](https://www.nuget.org/packages/s4ndr0ne.SimpleMediator)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![.NET Standard 2.0](https://img.shields.io/badge/.NET%20Standard-2.0-512BD4?logo=dotnet)](https://learn.microsoft.com/dotnet/standard/net-standard)

## Core Features & Optimizations

- **🚀 Cached Dispatch & Low-Allocation Fast Path**: One typed wrapper per request/stream/notification type is created on first use and cached, so steady-state dispatch involves no reflection. On the first call for a given `(TRequest, TResponse)`, the wrapper probes whether pre-handlers, post-handlers, or pipeline behaviors exist; when none are registered, subsequent calls skip `GetServices<...>()` array allocations and async state machines entirely. For single-behavior pipelines, it resolves via direct `GetService<T>()` eliminating array allocations, with dedicated zero-loop execution. Synchronous handlers can implement `IValueTaskRequestHandler<,>` and be dispatched via `ISender.SendValueTask` to avoid the `Task<TResponse>` allocation when they complete synchronously.
- **🛡️ Scope Correctness**: Scoped services (like `DbContext` or `UnitOfWork`) are shared correctly between your controllers and handlers, and resolving the mediator from the root provider — which would silently turn every one of them into a process-wide singleton — throws `MediatorScopeException` when it is resolved. See [Resolve the mediator from a scope](#2-resolve-the-mediator-from-a-scope-not-from-the-root).
- **✂️ Segregated interfaces**: depend on `ISender` (requests and streams) or `IPublisher` (notifications) instead of the full `IMediator`.
- **🌊 Async Streaming (`IStreamRequest<TResponse>`)**: First-class `IAsyncEnumerable<TResponse>` streaming via `ISender.CreateStream`, complete with ordered `IStreamPipelineBehavior<TRequest, TResponse>` and full Source Generator / Native AOT support.
- **⚡ Configurable Notification Dispatch & Pipeline**: Notification handlers run **sequentially by default** — safe to share a scoped service (like `DbContext`) across handlers — and can opt into parallel execution (`Task.WhenAll`), custom `INotificationPublisher` strategies, and ordered `INotificationBehavior<TNotification>` middleware.
- **🔗 Advanced Request Pipeline**: Supports `IPipelineBehavior`, `IPreRequestHandler`, `IPostRequestHandler`, and `IRequestExceptionHandler`, with ordering and open generics — including **open-generic request handlers** for generic requests.
- **📊 Built-in Zero-Dependency Telemetry**: Opt-in `ActivitySource` and `Meter` (`SimpleMediatorDiagnostics`) via `options.EnableTelemetry = true`, with zero overhead when disabled or when no listener is attached.
- **✂️ Native AOT & Multi-Project Module Support**: the optional `s4ndr0ne.SimpleMediator.SourceGenerator` package discovers handlers at compile time and emits `AddSimpleMediatorGenerated`, plus `[assembly: GenerateSimpleMediatorModule]` so referenced domain/application assemblies can expose `internal` handlers without reflection. See [AOT & Trimming](#aot--trimming).
- **📦 Minimal Dependencies**: Built on top of `Microsoft.Extensions.DependencyInjection.Abstractions`.
- **🎯 Target frameworks**: `net8.0`, `net10.0` and `netstandard2.0` (for legacy consumers such as .NET Framework 4.7.2+; on netstandard2.0, `IAsyncDisposable`, `IAsyncEnumerable<T>`, and `ValueTask` come from `Microsoft.Bcl.AsyncInterfaces`, and implementers of `IOrderedPipelineBehavior` / `IRequestExceptionHandler<,>` must declare `Order` explicitly because default interface members are not supported).

## Installation
This library is intended to be used as a NuGet package. To install it, use the .NET CLI:
```bash
dotnet add package s4ndr0ne.SimpleMediator
```

For trimming or Native AOT, install the source generator instead (it depends on the runtime package) and use `AddSimpleMediatorGenerated`; see [AOT & Trimming](#aot--trimming):
```bash
dotnet add package s4ndr0ne.SimpleMediator.SourceGenerator
```

The optional provider-agnostic outbox contracts and hosted dispatcher are a separate package:
```bash
dotnet add package s4ndr0ne.SimpleMediator.Outbox
```

## Supported DI container

SimpleMediator supports **only Microsoft.Extensions.DependencyInjection** (the default container of
ASP.NET Core, the Generic Host, Azure Functions and Worker Services). Every behaviour documented here
— scope handling, the root-mediator guard, open-generic resolution and constraint filtering, the
order in which `GetServices<T>()` returns handlers and behaviors, disposal of custom-mapped handlers —
is implemented and tested against that container only.

Third-party containers plugged in through `IServiceProviderFactory` (Autofac, Lamar, DryIoc,
SimpleInjector, …) are **not supported**. They may appear to work, but known differences include:

- the root-mediator guard relies on how Microsoft DI resolves `IServiceScopeFactory`; on another
  container it silently never fires, so a root-owned mediator is no longer detected;
- enumeration order, open-generic constraint handling and disposal semantics differ between
  containers, which changes behavior ordering and "one handler per request" detection.

If you must use another container, keep the mediator and its handlers in a Microsoft DI
`IServiceCollection` and validate the behaviours your application relies on with your own tests.

## Getting Started

### 1. Dependency Injection
Register SimpleMediator in your `Program.cs` or `Startup.cs`.

```csharp
using SimpleMediator;
using SimpleMediator.Interfaces;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddSimpleMediator(options =>
{
    // Scan for request, notification, pre/post, and exception handlers.
    options.RegisterAssembly(typeof(Program).Assembly);
    // Register pipeline behaviors explicitly with AddBehavior.
});

var serviceProvider = services.BuildServiceProvider();
```

Handlers discovered by `RegisterAssembly` and behaviors registered with `AddBehavior` use the
**Scoped** lifetime by default. Set `options.DefaultLifetime` to `Transient` or `Singleton` to
change the lifetime used for those registrations. This setting does not change manually registered
services or the mediator interfaces (`IMediator`, `ISender`, and `IPublisher`), which are transient.
Custom-mapped open-generic request handlers follow `DefaultLifetime` too; their activation and
disposal rules are described in [Open-generic request handlers](#open-generic-request-handlers).

### 2. Resolve the mediator from a scope (not from the root)

This is a **hard requirement**, not a style preference.

`IMediator` resolves every handler, pre/post handler, behavior, and exception handler from the
provider it was created with. A mediator created from the **root** provider therefore resolves
scoped services — your `DbContext`, unit of work, tenant context, current-user accessor — from the
root, where MS DI treats them as one process-wide instance shared by every concurrent request. The
failure is silent: nothing throws, you just get a non-thread-safe context serving all traffic.

```csharp
// Correct: one scope per HTTP request (ASP.NET Core does this for you when you inject IMediator
// into a controller or minimal-API endpoint).
using var scope = serviceProvider.CreateScope();
var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
await mediator.Send(new PingRequest("Hello"));
```

Resolving `IMediator`, `ISender` or `IPublisher` from the root provider throws
`MediatorScopeException` at the moment it is resolved. For a singleton that injects the mediator
this happens when the singleton is first constructed (at startup if it is created eagerly, e.g. a
hosted service), so the mistake surfaces as an exception instead of as shared state under load.
The guard covers both resolution through DI and a `Mediator` constructed by hand with
`new Mediator(rootProvider)`. To accept the
root-owned trade-off deliberately — only correct when *every* handler dependency is a singleton —
set:

```csharp
services.AddSimpleMediator(options => options.RequireScopedMediator = false);
```

#### Long-lived components: background services, hosted services, queue consumers

Inject `IServiceScopeFactory` (not `IMediator`) and create a scope per unit of work. The
`CreateMediatorScope()` helper owns the scope and the mediator together so they cannot drift apart:

```csharp
public sealed class OrderConsumer(IServiceScopeFactory scopeFactory, ILogger<OrderConsumer> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var order in ReadOrdersAsync(stoppingToken))
        {
            // One scope per message: scoped dependencies are created and released with it.
            await using var mediatorScope = scopeFactory.CreateMediatorScope();
            await mediatorScope.Mediator.Send(new ProcessOrder(order), stoppingToken);
        }
    }
}
```

`CreateMediatorScope()` has overloads for both `IServiceProvider` and `IServiceScopeFactory`, and
the returned `IMediatorScope` exposes `Mediator` and `ServiceProvider` and implements both
`IDisposable` and `IAsyncDisposable`.

> **How the check works.** MS DI gives the root provider and every scope the same runtime type, so
> the discriminator is the scope factory: `IServiceScopeFactory` always resolves to the container's
> root scope. A service resolved *from* the root is handed that exact object as its
> `IServiceProvider`; the public root `ServiceProvider` (what `new Mediator(root)` receives) is not
> that object but resolves `IServiceProvider` to it. A caller-created scope matches neither. The
> comparison is advisory by design — a container that wires the scope factory differently simply
> does not trigger the guard instead of rejecting a valid mediator. This is one of the reasons only
> Microsoft DI is supported (see [Supported DI container](#supported-di-container)).


## Usage

### `ISender`, `IPublisher` and `IMediator`

`IMediator` is the union of two narrower interfaces:

| Interface | Members | Typical consumer |
|---|---|---|
| `ISender` | `Send<TResponse>(IRequest<TResponse>)`, `Send(IRequest)`, `SendValueTask<TResponse>(IRequest<TResponse>)` (extension), `CreateStream<TResponse>(IStreamRequest<TResponse>)` | controllers, endpoints, application services |
| `IPublisher` | `Publish<TNotification>(TNotification)` | domain-event dispatchers, outbox relays |
| `IMediator : ISender, IPublisher` | all of the above | components that need both |

`AddSimpleMediator` registers all three as transient services. `ISender` and `IPublisher` forward to
the `IMediator` registration, so replacing `IMediator` (for example with a test double registered
before `AddSimpleMediator`) is honoured by all three. The same scope rules apply: resolve them inside
the request or operation scope.

```csharp
public sealed class OrdersController(ISender sender) : ControllerBase
{
    [HttpPost]
    public Task<OrderId> Create(CreateOrder command, CancellationToken ct) => sender.Send(command, ct);
}

public sealed class DomainEventDispatcher(IPublisher publisher)
{
    public async Task DispatchAsync(IEnumerable<INotification> events, CancellationToken ct)
    {
        foreach (var domainEvent in events)
        {
            await publisher.Publish(domainEvent, ct); // dispatched on the runtime type
        }
    }
}
```

### Request/Response
Requests are point-to-point messages that return a result.

```csharp
// 1. Define Request
public record PingRequest(string Message) : IRequest<string>;

// 2. Define Handler
public class PingRequestHandler : IRequestHandler<PingRequest, string>
{
    public Task<string> Handle(PingRequest request, CancellationToken ct) 
        => Task.FromResult($"Pong: {request.Message}");
}

// 3. Send via Mediator
var response = await mediator.Send(new PingRequest("Hello"));
```

> **AOT/trimming:** `AddSimpleMediator` scans assemblies and creates dispatch wrappers through
> reflection, so it is annotated as trim/AOT-unsafe. For trimmed or Native AOT applications use the
> source-generated `AddSimpleMediatorGenerated` instead; see [AOT & Trimming](#aot--trimming).

> **Request matching is exact.** Dispatch uses the request's concrete runtime type, so a handler registered for a base request does not handle a derived request. Although `IRequestHandler<in TRequest, TResponse>` is contravariant, the built-in DI lookup used by the mediator resolves the exact closed request type.

#### Synchronous Completion Handlers (`IValueTaskRequestHandler<,>`)
For high-throughput endpoints or in-memory operations where requests often complete synchronously without awaiting asynchronous I/O, implement `IValueTaskRequestHandler<TRequest, TResponse>`:

```csharp
// 1. Define Request
public record PingRequest(string Message) : IRequest<string>;

// 2. Define ValueTask Handler
public class PingRequestHandler : IValueTaskRequestHandler<PingRequest, string>
{
    public ValueTask<string> Handle(PingRequest request, CancellationToken ct)
        => new($"Pong: {request.Message}"); // No Task<TResponse> allocation on synchronous completion
}

// 3. Send via ISender / IMediator
// ValueTask fast path:
ValueTask<string> response = sender.SendValueTask(new PingRequest("Hello"));

// Standard Send is also compatible (automatically adapted):
string responseSync = await sender.Send(new PingRequest("Hello"));
```

The fast path applies when the request has a single `IValueTaskRequestHandler<,>`, no pre-/post-handlers or pipeline behaviors are configured, and no telemetry listener is attached. With telemetry enabled and a listener active, `SendValueTask` falls back to the standard `Task`-based pipeline (wrapped in a `ValueTask`) so the request is still traced correctly.

### Streaming (`IStreamRequest<TResponse>`)
Stream requests return an `IAsyncEnumerable<TResponse>` for progressive/chunked results (e.g., LLM token streams, large dataset queries, SSE endpoints).

```csharp
// 1. Define Stream Request
public record CounterStream(int Count) : IStreamRequest<int>;

// 2. Define Stream Handler
public class CounterStreamHandler : IStreamRequestHandler<CounterStream, int>
{
    public async IAsyncEnumerable<int> Handle(
        CounterStream request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 1; i <= request.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return i;
        }
    }
}

// 3. Consume via ISender / IMediator
await foreach (var item in mediator.CreateStream(new CounterStream(5), ct))
{
    Console.WriteLine(item);
}
```

Stream requests support ordered pipeline behaviors via `IStreamPipelineBehavior<TRequest, TResponse>` and `options.AddStreamBehavior(...)`:

```csharp
public class LoggingStreamBehavior<TRequest, TResponse> : IStreamPipelineBehavior<TRequest, TResponse>
    where TRequest : IStreamRequest<TResponse>
{
    public int Order => 0;

    public async IAsyncEnumerable<TResponse> Handle(
        TRequest request,
        StreamHandlerDelegate<TResponse> next,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in next().WithCancellation(ct).ConfigureAwait(false))
        {
            yield return item;
        }
    }
}
```

When a token is passed to `CreateStream(request, ct1)` and/or `.WithCancellation(ct2)`, SimpleMediator combines both tokens and propagates the effective `CancellationToken` through every `IStreamPipelineBehavior` and into the stream handler. For `Transient` custom-mapped open-generic stream handlers, a fresh instance is created at the start of each enumeration and disposed when that enumeration completes.

### Notifications
Notifications are broadcast messages sent to every registered handler.

```csharp
// 1. Define Notification
public record UserCreated(string Email) : INotification;

// 2. Multiple Handlers
public class WelcomeEmailHandler : INotificationHandler<UserCreated> { ... }
public class AnalyticsHandler : INotificationHandler<UserCreated> { ... }

// 3. Publish
await mediator.Publish(new UserCreated("user@example.com"));
```

#### Dispatch strategy, custom `INotificationPublisher`, and `INotificationBehavior`
Publishing a notification with **no** registered handler is a silent no-op, not an error. By default handlers run **sequentially** (`NotificationPublishStrategy.Sequential`). This is the safe choice: all handlers share the same DI scope, so a scoped, non-thread-safe service (e.g. `DbContext`) is never touched concurrently. If a handler throws, the remaining handlers are not invoked. Every notification handler must return a non-null `Task`; returning `null` fails with `InvalidOperationException` in sequential mode and follows the same single-failure contract in parallel mode.

Opt into parallel dispatch only when handlers are independent, or supply a custom `INotificationPublisher` / `INotificationBehavior<TNotification>`:

```csharp
// Optional: custom publisher implementation (overrides NotificationPublishStrategy)
// services.AddSingleton<INotificationPublisher, ResilientNotificationPublisher>();

services.AddSimpleMediator(options =>
{
    options.RegisterAssembly(typeof(Program).Assembly);
    options.NotificationPublishStrategy = NotificationPublishStrategy.Parallel;
    // Optional: ordered notification middleware (open-generic or closed)
    // options.AddNotificationBehavior(typeof(NotificationLoggingBehavior<>));
});
```

In `Parallel` mode handlers run via `Task.WhenAll`. If exactly one handler fails, its original exception is rethrown; if more than one fails, an `AggregateException` carrying **all** failures is thrown (not just the first). Cancellation retains its dedicated `OperationCanceledException` behavior.

> **Notification matching is exact, not contravariant.** Although `INotificationHandler<in TNotification>` is declared contravariant, Microsoft DI resolves handlers by the exact closed type that is published. A handler registered as `INotificationHandler<INotification>` (or for any base type) will **not** receive derived concrete notifications — register handlers for the concrete notification type you publish.

### Pipeline Behaviors
Behaviors allow you to wrap requests with cross-cutting concerns (Logging, Validation, Caching).

```csharp
public class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public int Order => 1; // Control execution order

    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        Console.WriteLine($"Handling {typeof(TRequest).Name}");
        return await next(ct);
    }
}
```

Register behaviors via `AddBehavior`. Execution order is controlled by each behavior's `Order` property (lower runs first / outermost). Equal values run in registration order (FIFO): the first registered behavior is outermost and runs first, like MediatR and ASP.NET Core middleware. `Order` is a default interface member defaulting to `0`, so a behavior may omit it entirely; `IRequestExceptionHandler<,>.Order` has the same default, so both ordering contracts behave identically. Assembly scanning does not register behaviors; add each one explicitly. You can register an open generic type or a closed type bound to a specific request/response pair:

```csharp
services.AddSimpleMediator(options =>
{
    options.RegisterAssembly(typeof(Program).Assembly);
    options.AddBehavior(typeof(LoggingBehavior<,>)); // open generic, applies to every request
    options.AddBehavior(typeof(MySpecificBehavior)); // closed, implements IPipelineBehavior<MyRequest, MyResponse>
});
```

`Order` is read **once per request**, so it may depend on scoped state, but it must be *stable for
the duration of a single request*: the pipeline snapshots the values and then sorts, instead of
re-reading the property on every comparison. A behavior whose `Order` changes between reads cannot
produce an inconsistent sort.

Registering the same behavior type for the same request/response pair **twice with different
lifetimes** is reported as a configuration error rather than silently resolved. `TryAddEnumerable`
keeps the first registration and discards the second, which would otherwise make the effective
lifetime depend on module registration order.

### Transactional Outbox (optional package)

The separate `s4ndr0ne.SimpleMediator.Outbox` package provides provider-agnostic storage/serialization
contracts, `IOutboxPublisher`, `IOutboxSignal`, and a hosted dispatcher. It intentionally does not choose a database,
serializer, or schema. Register your implementations and the package services:

```csharp
services.AddSimpleMediator(options => options.RegisterAssembly(typeof(Program).Assembly));
services.AddScoped<IOutboxStore, MyOutboxStore>();
services.AddSingleton<IOutboxSerializer, MyOutboxSerializer>();
services.AddSimpleMediatorOutbox(options =>
{
    options.BatchSize = 32;
    options.PollingInterval = TimeSpan.FromSeconds(5);
    options.ClaimFullBatch = true;        // Claim the whole batch up front to reduce database round-trips
    options.MaxDegreeOfParallelism = 4;   // Dispatch up to 4 leased messages concurrently in isolated DI scopes
    // Optional: custom exponential backoff / jitter per failed attempt
    // options.RetryDelayProvider = (lease, ex) => TimeSpan.FromSeconds(10);
    // Optional: defer wakeup signal until after your explicit DB transaction commits
    // options.PulseOnEnqueue = false;
});
```

Inject `IOutboxPublisher` where notifications are raised and call `EnqueueAsync` (which persists via `IOutboxStore.EnqueueAsync` and, when `PulseOnEnqueue` is `true`, pulses `IOutboxSignal` immediately so the background worker wakes up without waiting for `PollingInterval`; when `EnqueueAsync` runs inside an uncommitted database transaction, set `PulseOnEnqueue = false` and call `IOutboxSignal.Pulse()` after committing). Both `OutboxPublisher` and `OutboxDispatcherService` use `TimeProvider` (defaulting to `TimeProvider.System` via `TryAddSingleton`) for deterministic testing. While messages wait in a claimed batch or run inside a handler, the worker renews leases seamlessly every `LeaseRenewalInterval` (20 seconds by default, less than the one-minute default lease, compensated for renewal latency) across deserialization, publication, and finalization without a handoff gap; a lost lease cancels dispatch. If `RetryDelayProvider` throws, the dispatcher logs a warning and falls back to `RetryDelay`. Delivery is **at least once**, not exactly once: a process can fail after a handler ran but before the row was marked processed, so notification handlers should be idempotent. `ClaimBatchAsync` must atomically lease ready rows across workers and return a unique `OutboxLease.LeaseToken` per claim. `RenewLeaseAsync`, `MarkProcessedAsync` and `MarkFailedAsync` must act only when that token is still current; `RenewLeaseAsync` returns `false` when the lease expired or another worker reclaimed the message. The store implementation owns persistence schema, attempt limits, and dead-letter policy.

### Pre / Post Request Handlers
Lightweight hooks that run *inside* the behavior pipeline, right before or after the main handler.

- `IPreRequestHandler<TRequest, TResponse>`: `Task Handle(TRequest request, CancellationToken)`
- `IPostRequestHandler<TRequest, TResponse>`: `Task Handle(TRequest request, TResponse response, CancellationToken)`

### Open-Generic Request Handlers
A single handler can serve a generic request for every closed type argument. Both the request and the handler are open generics:

```csharp
public record EchoRequest<T>(T Value) : IRequest<T>;

public class EchoHandler<T> : IRequestHandler<EchoRequest<T>, T>
{
    public Task<T> Handle(EchoRequest<T> request, CancellationToken ct) => Task.FromResult(request.Value);
}

// Discovered automatically by RegisterAssembly — no explicit registration needed.
int n   = await mediator.Send(new EchoRequest<int>(42));      // -> 42
string s = await mediator.Send(new EchoRequest<string>("hi")); // -> "hi"
```

The handler is closed to the concrete request type on first use (the match and its construction factory are cached), and its constructor dependencies are injected from the current DI scope. The one-handler-per-request rule still applies: if both a closed and an open-generic handler match the same request, `Send` throws.

There are two open-generic paths. A native-compatible handler lines its implementation parameters up 1:1 with the service contract:

```csharp
public class GenericHandler<TRequest, TResponse> : IRequestHandler<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public Task<TResponse> Handle(TRequest request, CancellationToken ct) => /* ... */;
}
```

Native-compatible handlers are registered as ordinary open-generic DI services. They follow `DefaultLifetime`, are disposed by the container, and behave exactly like closed handlers. Custom-mapped handlers such as `EchoHandler<T> : IRequestHandler<EchoRequest<T>, T>`, `VtEchoHandler<T> : IValueTaskRequestHandler<EchoRequest<T>, T>`, or `StreamEchoHandler<T> : IStreamRequestHandler<StreamEchoRequest<T>, T>` cannot be closed by Microsoft DI, so they use SimpleMediator's type-argument matcher and are activated by SimpleMediator itself, outside the native registration path.

> **Lifetime of custom-mapped open-generic handlers.** These follow `DefaultLifetime` exactly like
> every other handler. Concretely:
>
> | `DefaultLifetime` | Where the instance lives | Built from | Disposed by |
> |---|---|---|---|
> | `Transient` (not the default) | one per `Send` / `CreateStream` | the current scope | SimpleMediator, at the end of the request or stream enumeration |
> | `Scoped` (the default) | one per DI scope | the current scope | the scope |
> | `Singleton` | one per application | **the root provider** | the root provider |
>
> The bounded resolution-plan cache stores closed types and factories, not handler instances.
> Scoped and singleton handler instances live in their respective lifetime stores, keyed by closed
> implementation and request/response types; evicting a plan never recreates a live instance.
> Disposal is tracked after handler activation so Microsoft DI's reverse-order disposal tears down
> scoped and singleton custom-mapped handlers **before** the constructor dependencies they captured.
>
> The `Singleton` row is the subtle one. A singleton custom-mapped handler is built once and reused
> forever, so it must not be built from a request scope: it would capture that scope's `DbContext`
> and keep handing out an instance whose scope was already disposed. SimpleMediator therefore builds
> singleton custom handlers from the **root** provider, and — because "the root scope's `DbContext`
> shared for the whole process" is almost never what an application wants — it **rejects** a singleton
> custom-mapped handler whose registered constructor dependency graph contains a `Scoped` or
> `Transient` dependency:
>
> ```
> Open-generic request handler 'MyHandler<T>' is registered as a Singleton, but its
> dependency graph includes 'AppDbContext', which is registered as Scoped. ...
> ```
>
> This check runs on every `AddSimpleMediator` call, not only under `ValidateOnBuild`. It reads
> lifetimes the way Microsoft DI resolves them:
>
> - a single dependency uses its **last** registration (matching its key, if any, with `KeyedService.AnyKey` fallback matching Microsoft DI's resolution precedence); an
>   `IEnumerable<T>` dependency is rejected if **any** matching registration is `Scoped` or `Transient`;
> - a dependency closed over the handler's own type parameter (for example
>   `Handler<T>(IRepo<T> repo)` or `ILogger<Handler<T>>`) is checked against its open-generic
>   registration (`IRepo<>`, `ILogger<>`); with no open-generic registration its lifetime is
>   unknowable up front and the handler is rejected;
> - the constructor marked `[ActivatorUtilitiesConstructor]` is checked, otherwise every public
>   constructor.
>
> The check recursively follows registered implementation types, including keyed dependencies.
> Factory registrations and dependencies resolved dynamically through `IServiceProvider` cannot be
> inspected at registration time. Enable the host's `ValidateScopes` (and `ValidateOnBuild`) to
> catch scope violations in those cases.
>
> Handler decoration is not supported by the single-handler resolver; use `IPipelineBehavior<,>` for
> cross-cutting concerns.


> **Matcher scope:** type-argument inference covers the common shapes — direct parameters (`IRequestHandler<Query<T>, Result<T>>`), nested generics, and single-dimension arrays (`IRequestHandler<ArrayRequest<T>, T[]>`). It is a deliberately simplified unifier; exotic signatures (multi-dimensional arrays, by-ref/pointer types, deeply mixed constructions) may not resolve. Unsupported open-generic mappings are rejected during registration. When in doubt, register a closed handler. Startup validation checks ambiguities for closed request types represented in the service registrations; it cannot predict every request type an application may send.

### Exception Handlers
Recover from (or observe) exceptions thrown anywhere in a request's processing — the handler, its pre/post handlers, any behavior, **and the construction of any of them**.

```csharp
public class ValidationExceptionHandler : IRequestExceptionHandler<CreateUser, UserResult>
{
    public Task Handle(CreateUser request, Exception exception,
        RequestExceptionHandlerState<UserResult> state, CancellationToken ct)
    {
        if (exception is ValidationException) state.SetHandled(UserResult.Invalid()); // swallow + substitute
        return Task.CompletedTask; // leaving it un-handled rethrows the original exception
    }
}
```

Handlers run in **ascending `Order`** (a default interface member, default `0`); equal values preserve DI resolution order. The value is read once per resolution, so it may depend on scoped state. The first handler to call `SetHandled` supplies the response returned to the caller and short-circuits the rest. If none handles the exception, it is rethrown with its original stack trace. A **catch-all** handler is just an open generic — `class LogExceptions<TRequest, TResponse> : IRequestExceptionHandler<TRequest, TResponse>` — and is picked up automatically by assembly scanning. Assembly scanning orders candidate types by `FullName`, so discovery is deterministic; still, assign distinct `Order` values when a fixed relative order matters.

If an exception handler itself throws, the mediator throws an `AggregateException` containing both the original request exception and the exception-handler failure.

#### Exactly what reaches an exception handler

This is worth being precise about, because a global catch-all is often used for logging and metrics
and silently misses some failures.

| Failure | Routed to `IRequestExceptionHandler<,>`? |
|---|---|
| The handler's `Handle` throws | yes |
| A pre-handler, post-handler, or behavior's `Handle` throws | yes |
| A behavior's `Handle` returns `null` | yes |
| **A behavior, pre/post handler, or request handler fails to be constructed** (missing dependency, bad configuration, throwing constructor) | **yes** |
| A handler returns `null` instead of a `Task` | yes, as an `InvalidOperationException` naming the handler |
| `OperationCanceledException` from anywhere | **no** — cancellation is control flow, never offered |
| No handler, or more than one handler, matches the request | **no** — see below |
| The exception handlers themselves cannot be constructed | **no** — the original exception wins |

**Handler selection is not a request failure.** `RequestHandlerResolutionException` (an
`InvalidOperationException`) is raised with `IsResolutionError == true` when no handler or more than
one handler matches. Resolution errors are deliberately *not* offered to exception handlers: letting
a catch-all observe them would hide a wiring bug behind whatever substitute response the handler
returns, and an exception handler that cannot itself be constructed would replace a precise diagnostic
with an unrelated DI error. If user handler code itself throws `RequestHandlerResolutionException`
(`IsResolutionError == false`), it is treated as a normal request failure and routed to exception
handlers. The same exception type is raised by the startup validators, so `ValidateOnBuild` and the
first failing request report identical wording.

**A broken exception pipeline never masks the request failure.** If the
`IRequestExceptionHandler<,>` instances cannot themselves be resolved, the original request
exception is rethrown rather than being replaced by the DI error — the caller still sees the thing
that actually went wrong.

> **Partial commits.** An exception handler can substitute a response for a request whose handler
> has *already* committed work (for example a `POST` handler succeeded and a post-handler then
> failed). SimpleMediator offers no transaction or outbox, and the substitution is not a rollback:
> the caller receives a "successful" shape while the write stands. Use a behavior that opens a
> transaction around `next(ct)`, or an outbox, if you need atomicity.


> **Cancellation is never swallowed:** an `OperationCanceledException` is treated as control flow, not as an error — it is *never* offered to `IRequestExceptionHandler<,>` and propagates straight to the caller, regardless of whether the cancellation originated from the request's own `CancellationToken` or from a linked/alien token a behavior or handler observed. Likewise, when notification handlers run in `Parallel` and every faulted handler throws `OperationCanceledException` while the supplied token is cancelled, `Publish` surfaces the `OperationCanceledException` itself rather than an `AggregateException` wrapping it.

## Startup Validation
Configuration mistakes involving a closed request registration (duplicate handlers, or a closed handler also matched by an open-generic handler) otherwise surface only on the first call that hits them. Opt into fail-fast validation so these known conflicts are caught during registration:

```csharp
services.AddSimpleMediator(options =>
{
    options.RegisterAssembly(typeof(Program).Assembly);
    options.ValidateOnBuild = true; // throws from AddSimpleMediator on a bad configuration
});

// …or validate explicitly, anywhere after registration:
services.ValidateSimpleMediator();
```

Basic structural validation runs during **every** `AddSimpleMediator` call, with no opt-in:

- open-generic mappings that Microsoft DI cannot close, and scanned open-generic request handlers with no inferable mapping;
- concrete handler/behavior implementations that are abstract, non-public-constructor, or not activatable by DI;
- a `Singleton` custom-mapped open-generic handler whose registered constructor dependency graph contains a `Scoped` or `Transient` service (including keyed dependencies; see [Lifetimes of custom-mapped open-generic handlers](#open-generic-request-handlers));
- `RequireScopedMediator` set to conflicting values by different `AddSimpleMediator` calls;
- a handler or behavior registered twice for the same service/request slot with conflicting lifetimes across modular calls.

`ValidateOnBuild` (or an explicit `services.ValidateSimpleMediator()`) additionally enables the *conflict* checks, which are the ones that would otherwise surface on live traffic:

- multiple registrations for the same request or stream handler slot, counting `IRequestHandler<,>` and `IValueTaskRequestHandler<,>` together (whether by type, factory, or instance);
- a closed request or stream handler that is *also* matched by a scanned custom-mapped open-generic handler or by a native DI open-generic `IRequestHandler<,>`, `IValueTaskRequestHandler<,>`, or `IStreamRequestHandler<,>` registration;
- duplicate open-generic registrations, unconstrained native open-generic handlers overlapping other open-generic handlers, or a single custom-mapped open-generic handler implementing both `IRequestHandler<,>` and `IValueTaskRequestHandler<,>` for the same request pattern.

Conflict validation can only see request types that have a closed registration; it cannot predict every request type an application may send. The singleton check recursively inspects registered implementation types for custom-mapped open-generic handlers, but cannot inspect factory registrations or dependencies resolved dynamically through `IServiceProvider`. Enable the host provider's `ValidateOnBuild` and `ValidateScopes` as additional safeguards for the rest of the application's service graph.

> **Recommended for production:** set `options.ValidateOnBuild = true`. Without it, a duplicate handler or
> an ambiguity surfaces as a `RequestHandlerResolutionException` on the *first request* that hits it
> — i.e. in production, under load, on one endpoint.

> **Modular registration:** `AddSimpleMediator` may be called more than once — e.g. once per module. Closed handlers accumulate, and scanned open-generic handlers are merged across calls. Scanned types are ordered by `FullName` within each assembly so composition does not depend on reflection enumeration order. Explicitly configured `NotificationPublishStrategy` and `OpenGenericResolutionCacheCapacity` override previous values; a later call that leaves them at their defaults preserves the existing module configuration. `RequireScopedMediator` follows the same rule — a call that does not set it keeps the earlier value — with one addition: two calls that set it explicitly to *different* values throw `InvalidOperationException`, so one module cannot silently disable the guard for the others. Once `ValidateOnBuild` is enabled by any module—or `ValidateSimpleMediator()` is called explicitly (even before `AddSimpleMediator`)—subsequent modular calls keep validation enabled so newly added registrations are checked as part of the accumulated composition. In source-generated mode (`AddSimpleMediatorGenerated`), `ValidateOnBuild` runs a trim- and AOT-safe subset covering duplicate closed handlers, concrete implementation activation rules, and basic open-generic descriptor shapes.

## Assembly Scanning Rules

Scanning is indiscriminate within the assemblies you register, so it is worth knowing exactly what is
considered and what is skipped.

**Registered:** closed types implementing `IRequestHandler<,>`, `IValueTaskRequestHandler<,>`, `IStreamRequestHandler<,>`, `INotificationHandler<>`,
`IPreRequestHandler<,>`, `IPostRequestHandler<,>`, or `IRequestExceptionHandler<,>`; open generic
implementations of the same interfaces. A type implementing several of them is registered for each.

**Skipped silently (never a startup error):**

- an open generic **nested inside a generic type** — `Outer<T>.Handler<TU>`. Nothing in the
  application can supply `Outer<T>`'s argument, so no caller can ever close it. Such a type used to
  abort the whole composition root, which meant one unreachable type could take the application down
  at startup.
- any other type that still has unbound generic parameters.
- everything in SimpleMediator's own assembly. The scanner never registers its internal adapter
  types (such as `ValueTaskRequestHandlerAdapter<,> : IRequestHandler<,>`) as user handlers.
- anything excluded by a type filter.

**Custom-mapped open generics:** an *inferable* open-generic request or stream handler whose mapping Microsoft
DI cannot close (for example `EchoHandler<T> : IRequestHandler<EchoRequest<T>, T>`,
`ValueTaskEchoHandler<T> : IValueTaskRequestHandler<EchoRequest<T>, T>`, or
`StreamEchoHandler<T> : IStreamRequestHandler<StreamEchoRequest<T>, T>`) is registered through
SimpleMediator's matcher and activated with the configured `DefaultLifetime`. One that is not
inferable is a configuration error. A type that mixes a natively compatible request/stream-handler
interface with a custom-mapped one is rejected at startup, because otherwise the same request would
be resolved both by DI and by the matcher.

To exclude types from discovery — generated code, obsolete handlers, a composition-root type that
happens to implement a handler interface — pass a filter:

```csharp
services.AddSimpleMediator(options =>
{
    options.RegisterAssembly(typeof(Program).Assembly, type => !type.IsDefined(typeof(ExcludeFromMediation)));
    options.RegisterAssembly(typeof(Contracts).Assembly, type => type.Namespace?.StartsWith("App.Handlers") == true);
});
```

Calling `RegisterAssembly` twice for the same assembly **narrows** the accepted set (both predicates
must pass) rather than replacing the earlier one, so modular composition cannot silently re-admit a
type another module excluded.


## Observability

### Built-in Telemetry (`SimpleMediatorDiagnostics`)
On `net8.0` and `net10.0`, SimpleMediator includes built-in, zero-dependency OpenTelemetry-compatible tracing and metrics via `SimpleMediatorDiagnostics`:

- **`ActivitySource`**: `SimpleMediatorDiagnostics.ActivitySourceName` (`"SimpleMediator"`)
- **`Meter`**: `SimpleMediatorDiagnostics.MeterName` (`"SimpleMediator"`)
  - `mediator.request.duration` (`ms`, tagged with `mediator.request.type` and `mediator.status`)
  - `mediator.notification.duration` (`ms`, tagged with `mediator.notification.type` and `mediator.status`)
  - `mediator.stream.duration` (`ms`, tagged with `mediator.request.type` and `mediator.status`)

Enable it on `SimpleMediatorOptions` and subscribe with OpenTelemetry:

```csharp
services.AddSimpleMediator(options =>
{
    options.RegisterAssembly(typeof(Program).Assembly);
    options.EnableTelemetry = true;
});

// With OpenTelemetry:
// builder.Services.AddOpenTelemetry()
//     .WithTracing(t => t.AddSource(SimpleMediatorDiagnostics.ActivitySourceName))
//     .WithMetrics(m => m.AddMeter(SimpleMediatorDiagnostics.MeterName));
```

When `EnableTelemetry` is `false` (the default) or no listener is attached (`HasListeners()`), telemetry adds zero overhead and zero allocations.

### Custom Pipeline Behaviors for Observability
You can also implement custom logging, metrics, tracing, and correlation IDs as ordinary pipeline behaviors (`IPipelineBehavior<,>`, `IStreamPipelineBehavior<,>`, or `INotificationBehavior<>`):

```csharp
public class TracingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private static readonly ActivitySource Source = new("SimpleMediator");
    private readonly ILogger<TracingBehavior<TRequest, TResponse>> _logger;

    public TracingBehavior(ILogger<TracingBehavior<TRequest, TResponse>> logger) => _logger = logger;

    public int Order => 0; // outermost: wraps everything else

    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        using var activity = Source.StartActivity(typeof(TRequest).Name); // OpenTelemetry span
        var sw = Stopwatch.StartNew();
        try
        {
            return await next(ct);
        }
        finally
        {
            _logger.LogInformation("{Request} handled in {Elapsed}ms", typeof(TRequest).Name, sw.ElapsedMilliseconds);
        }
    }
}

// services.AddSimpleMediator(o => o.AddBehavior(typeof(TracingBehavior<,>)));
```

The same shape covers metrics (increment counters), correlation IDs (read/propagate from the request or an ambient context), and structured error logging (log in a `catch` before rethrowing, or use an `IRequestExceptionHandler<,>`).

## Benchmarks

Repeatable microbenchmarks are provided in `benchmarks/SimpleMediator.Benchmarks`. Run them in Release mode with the BenchmarkDotNet harness:

```bash
dotnet run -c Release -f net10.0 --project benchmarks/SimpleMediator.Benchmarks -- --filter '*MediatorBenchmarks*'
```

The suite measures request dispatch against a direct handler call and compares sequential and parallel notification publication. Both the mediator and the baseline handler are resolved from a scope, and the baseline handler is `async`, so the comparison isolates mediator dispatch overhead instead of measuring a completed task against a state machine. `MediatorSend_WithBehaviors` measures the cost of a three-behavior chain. `SourceGeneratorBatchBenchmarks` compares reflection and source-generated dispatch across 50 sequential sends of the same request in each benchmark invocation; the handler completes synchronously so async scheduling does not dominate the measurement. Its results are normalized per send (`OperationsPerInvoke=50`), and the generated mode is warmed like the reflection mode, so this measures steady-state dispatch rather than startup or first-use wrapper creation. Run just this comparison with:

```bash
dotnet run -c Release -f net10.0 --project benchmarks/SimpleMediator.Benchmarks -- --filter '*SourceGeneratorBatchBenchmarks*'
```

BenchmarkDotNet reports runtime, operating system, CPU, throughput, and memory allocation; use its generated reports when comparing changes. Run on an otherwise idle machine and compare results only across matching hardware and runtime configurations. Use `net8.0` instead of `net10.0` to benchmark that target framework. For a quick harness check (not performance comparisons), append `--job Dry`.

## AOT & Trimming

SimpleMediator has two composition roots with identical configuration and runtime behavior:

| | `AddSimpleMediator` (reflection) | `AddSimpleMediatorGenerated` (source generator) |
|---|---|---|
| Handler discovery | Assembly scanning at startup | At compile time |
| Dispatch wrappers | `MakeGenericType` on first use | Pre-generated, closed types |
| Open generics (handlers, behaviors) | Closed at runtime by DI / SimpleMediator | Closed at compile time for every request/stream/notification the generator sees |
| Trimming / Native AOT | Not supported (`IL2026`/`IL3050` at `AddSimpleMediator`) | **Supported**: no trim/AOT warning, verified by a Native AOT binary in CI |

### Native AOT with the source generator

Install the generator package (it brings `s4ndr0ne.SimpleMediator` with it) and change one word in the composition root:

```bash
dotnet add package s4ndr0ne.SimpleMediator.SourceGenerator
```

```csharp
services.AddSimpleMediatorGenerated(options =>   // was: AddSimpleMediator
{
    options.RegisterAssembly(typeof(Program).Assembly);
    options.AddBehavior(typeof(LoggingBehavior<,>));
});
```

Everything else — `DefaultLifetime`, `NotificationPublishStrategy`, `ValidateOnBuild`, assembly filters, behavior ordering, scopes, `ISender`/`IPublisher`/`IMediator` — works unchanged. The generator emits an `internal` `AddSimpleMediatorGenerated` into the project that references it, so reference the generator from the project that composes the container.

#### Multi-Project Solutions with `internal` Handlers (`[assembly: GenerateSimpleMediatorModule]`)

In Clean Architecture or Modular Monolith solutions, handlers in referenced domain/application class libraries are often declared `internal`. By default, a source generator running only in the host project cannot reference `internal` types of another assembly.

Add the source generator package and `[assembly: GenerateSimpleMediatorModule]` to any referenced module project to emit a public module registration hook (`SimpleMediatorGeneratedModule_{ModuleName}.Populate(...)`) inside that assembly:

```csharp
// In MyCompany.Ordering.Application/AssemblyInfo.cs:
using SimpleMediator;

[assembly: GenerateSimpleMediatorModule("Ordering")]
```

When the host project calls `services.AddSimpleMediatorGenerated(...)`, its generator automatically discovers referenced assemblies marked with `[GenerateSimpleMediatorModule]` (when passed to `RegisterAssembly`), chains their `Populate` methods to register their `internal` and `public` closed handlers without reflection or `InternalsVisibleTo`, and closes any accessible open-generic handlers from those modules over message types declared in the host project.

What the generator sees, and therefore what works under AOT:

- **Assemblies**: the current project, any referenced assembly annotated with `[assembly: GenerateSimpleMediatorModule]`, plus every assembly passed to `RegisterAssembly` as `typeof(T).Assembly`, `typeof(T).GetTypeInfo().Assembly` or `Assembly.GetExecutingAssembly()`. At runtime, handlers are registered only for assemblies passed to `RegisterAssembly` (plus generated modules), in that order, and assembly filters receive the declared type (for an open-generic handler, its generic definition), exactly like scanning. Passing an assembly the generator could not scan throws at startup.
- **Requests, streams, and notifications**: every concrete message type in a scanned assembly, every message named by a closed handler, and the argument type of every `Send`/`CreateStream`/`Publish` call in the project. Generic messages such as `Echo<int>` are known from the `Send(new Echo<int>(...))` call site.
- **Open-generic handlers and behaviors** are closed for each known message that satisfies their constraints. Behaviors remain opt-in: only those passed to `AddBehavior`, `AddStreamBehavior`, or `AddNotificationBehavior` are registered.

Limitations of generated mode:

- A request, stream, or notification type that only exists at runtime (for example `Send(new Echo<T>(value))` inside a generic method) has no generated wrapper. Generated mode never falls back to reflection: the call fails with an exception that names the missing type (`RequestHandlerResolutionException` for requests/streams, `InvalidOperationException` for notifications). Send the closed type somewhere the generator can see it.
- Handlers must be accessible from the project where their registration is generated: `public`, `internal` in the same project, or `internal` in a referenced project annotated with `[assembly: GenerateSimpleMediatorModule]`. Private nested handlers are skipped with a warning.
- Open-generic request handlers that SimpleMediator closes itself in reflection mode (for example `EchoHandler<T> : IRequestHandler<Echo<T>, T>`) become ordinary closed DI registrations, so their lifetime is owned by Microsoft DI.
- `new Mediator(serviceProvider)` takes its dispatch strategy from the container it is given, so it is AOT-safe on a container composed with `AddSimpleMediatorGenerated`. To register handlers by hand in an AOT application, call `services.AddSimpleMediatorGenerated()` without options: it registers the generated dispatch table and no handler. A provider with no SimpleMediator registration at all can only use reflection; under Native AOT the `Mediator` constructor rejects it with an `InvalidOperationException` that explains the fix, instead of failing later on the first value-type request.
- Requires Roslyn 4.8 or later (.NET 8 SDK, Visual Studio 17.8). Generated code is C# 7.3 compatible.

Generator diagnostics (reported only in projects that call `AddSimpleMediatorGenerated` or declare `[GenerateSimpleMediatorModule]`):

| ID | Severity | Meaning |
|---|---|---|
| `SMG000` | Warning | The generator failed; no registrations were emitted |
| `SMG001` | Warning | More than one handler for the same request (fine only if an assembly filter excludes all but one) |
| `SMG002` | Warning | A handler, behavior or message is not accessible from generated code and was skipped |
| `SMG003` | Warning | A `Send`/`CreateStream`/`Publish` argument type contains type parameters, so it cannot be pre-generated |
| `SMG004` | Info | An open-generic handler or behavior matched no known message |
| `SMG005` | Warning | `AddBehavior` was not called with a `typeof(...)` expression |
| `SMG006` | Warning | The `RegisterAssembly` argument cannot be resolved at compile time |

[`samples/SimpleMediator.AotSample`](samples/SimpleMediator.AotSample) is published with Native AOT in CI; the publish must produce no trim/AOT warning and the self-checking native binary must pass request/response, void (`Unit`), value-type and open-generic dispatch, behaviors, pre/post handlers, notifications and exception handlers.

### Reflection mode and trimming

`AddSimpleMediator` and `ValidateSimpleMediator` are annotated with `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`: scanning, runtime generic instantiation and `ActivatorUtilities` cannot be made trim-safe. The dispatch APIs (`ISender`, `IPublisher`, `Mediator`) carry no annotation, because whether they are safe depends only on how the container was composed. The library itself is built with `IsAotCompatible` on `net8.0`/`net10.0`, so these are the only places trim/AOT warnings can surface.

> **Consumer builds with trimming or AOT.** A project with `PublishTrimmed` or `PublishAot` and
> `TreatWarningsAsErrors` fails to compile on `AddSimpleMediator` with `IL2026` and `IL3050`.
> Use `AddSimpleMediatorGenerated` instead. Suppressing the warnings does not make reflection mode
> work: handlers reachable only through scanning are trimmed away, and void or value-type
> responses fail at runtime under Native AOT.

The package does not inject transitive global usings into consumer projects. Add `using SimpleMediator.Interfaces;` explicitly, or enable the namespace in the consuming project if desired.

## Why SimpleMediator?

SimpleMediator uses a **hybrid approach**:
1. **Discovery**: Reflection is used once at startup to find handlers (or at compile time via the Source Generator).
2. **Wrapper creation**: The first time a request, stream, or notification type is used, SimpleMediator closes a generic wrapper type (`MakeGenericType`) and instantiates it once with `Activator.CreateInstance` (or uses the pre-generated wrapper); the instance is cached along with the `MediatorConfiguration` reference. Concurrent first use is coalesced so only one wrapper is created per cache key.
3. **Execution**: Subsequent calls reuse the cached wrapper, which calls your handler through ordinary typed generic code, while handlers and pipeline services are resolved through Microsoft Dependency Injection on every call so lifetimes and scopes remain correct.

### What the performance actually consists of

Per `Send`, on top of your handler's own work, SimpleMediator performs:

- one cache lookup keyed by `requestType` (`GetOrAddByPrimaryType`, with automatic fallback to `(requestType, responseType)` only when a request type implements multiple `IRequest<TResponse>` contracts) — lock-free on the hot path, isolated per `ServiceProvider` container via `MediatorRuntimeCache`, and with `MediatorConfiguration` already captured by the wrapper (avoiding any per-call `GetService<MediatorConfiguration>()` lookup);
- `GetServices<IRequestHandler<,>>()` for handler selection;
- **Fast path (no pre/post handlers or pipeline behaviors for `(TRequest, TResponse)`)**: after the first request probes the container once, subsequent requests skip `GetServices<IPreRequestHandler<,>>()`, `GetServices<IPostRequestHandler<,>>()` and `GetServices<IPipelineBehavior<,>>()` completely (0 array allocations, 0 extra DI lookups), allocate nothing for the dispatch itself (asserted by `AllocationRegressionTests` in the safety suite) and return the handler's `Task<TResponse>` directly without an `async` state machine when it completes synchronously;
- **Single-behavior fast path**: when exactly one pipeline behavior is registered (without pre/post-handlers), it is resolved directly via `GetService<IPipelineBehavior<,>>()` bypassing Microsoft DI's `T[1]` array allocation and order-cache lookups, and runs through `ExecuteWithSingleBehavior` with no step loop or delegate chain allocations;
- **Pipeline path (when multiple behaviors or pre/post handlers exist)**: resolves the registered behaviors/hooks, allocates one handler delegate plus one closure per behavior, snapshots `Order` (sorting only when registration order is not already sorted), and awaits the behavior chain;
- **Synchronous `ValueTask` dispatch**: handlers implementing `IValueTaskRequestHandler<,>` called via `ISender.SendValueTask` return `ValueTask<TResponse>` without allocating a heap `Task<TResponse>` when they complete synchronously, provided no pre-/post-handlers or pipeline behaviors are configured and no telemetry listener is attached.

Resolving the mediator itself (it is transient) costs two lookups: the configuration and, for the root guard, `IServiceScopeFactory`.

The cached wrapper removes reflection from the per-call path. No comparative benchmark against other mediator libraries is published; measure with the suite above rather than assuming a number.

The wrapper caches are **unbounded**: one small wrapper per request/response pair, stream type, or notification type actually dispatched, which is a finite set. They live on the container's configuration singleton, never in a static, so they are released with the container — the same lifetime for which Microsoft DI itself retains every service type it has resolved. A plugin host that unloads a collectible `AssemblyLoadContext` must therefore dispose the container that dispatched that context's types, as it already must for Microsoft DI. (Before 4.0 these caches were bounded at 1024 entries with FIFO eviction, which made dispatch cost jump for applications with more distinct request types than that.) The open-generic resolution-plan cache remains bounded by `OpenGenericResolutionCacheCapacity`.

## Known limitations

- Native AOT and trimming require the source generator (`AddSimpleMediatorGenerated`); reflection-based `AddSimpleMediator` does not support them. See [AOT & Trimming](#aot--trimming) for the generated mode's own limits.
- No `IPipelineContext` equivalent, so there is no way to pass per-request services or arguments alongside a request; everything flows through the ambient `IServiceProvider` of the mediator's scope.
- No handler decoration: one handler per request and no built-in decorator chain. Use `IPipelineBehavior<,>` (or `IStreamPipelineBehavior<,>` / `INotificationBehavior<>`) for cross-cutting concerns.
- Handler and notification matching is **exact**, not contravariant. A handler registered for a base request or notification does not receive derived ones, even though the interfaces are declared contravariant.
- No built-in per-request database transaction; use a behavior that opens a transaction around `next(ct)` and pair it with `s4ndr0ne.SimpleMediator.Outbox` when you need atomic persistence and event publishing; see [Partial commits](#exactly-what-reaches-an-exception-handler).
- Only Microsoft.Extensions.DependencyInjection is supported (see [Supported DI container](#supported-di-container)). The root-mediator guard is advisory and does not fire on other containers.

## License
This project is licensed under the MIT License. See the [LICENSE](LICENSE) file for details.

## Contributing
Contributions, pull requests, and corrections are welcome. Please open issues or submit PRs to propose improvements.
