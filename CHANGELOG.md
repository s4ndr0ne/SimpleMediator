# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [4.4.1] - 2026-12-14

### Added
- **`RequestHandlerResolutionException.IsResolutionError`:** distinguishes framework-raised handler selection/wiring failures (`IsResolutionError == true`, which bypass `IRequestExceptionHandler<,>`) from user code throwing `RequestHandlerResolutionException` directly (`IsResolutionError == false`, which is routed to exception handlers like any other request failure).

### Fixed
- **Registration — keyed services crash & instance/factory behavior lifetime conflict detection:** `ServiceCollectionExtensions.AddBehaviorDescriptor`, `ValidateSimpleMediator`, `MergeConfiguration`, and `MediatorRegistrationValidator.GetConfiguration` now skip keyed `ServiceDescriptor` entries before inspecting `ImplementationType`/`ImplementationInstance`, preventing `InvalidOperationException` on .NET 8+ when keyed services share the same `ServiceType`; `AddBehaviorDescriptor` also inspects `ImplementationInstance.GetType()` and typed `ImplementationFactory` return types so conflicting behavior lifetimes are detected consistently with `TryAddEnumerable`.
- **Registration — modular custom open-generic handler lifetime conflicts:** `MergeConfiguration` now preserves first-wins ordering and throws `InvalidOperationException` when multiple modular `AddSimpleMediator` calls discover the same custom-mapped open-generic request handler with conflicting lifetimes, instead of silently overwriting the first registration.
- **Registration — deterministic open-generic interface matching:** `SimpleMediatorOptions.Add*Behavior` and `MediatorRegistrationValidator.ValidateOpenGenericRegistrations` now check all implemented interfaces matching the service definition (`CanRegisterAnyWithNativeResolution`) instead of relying on `.FirstOrDefault()` reflection order.
- **Source Generator — `where T : new()` constraint validation (`CS0310` / `CS9040`):** `ModelBuilder.SatisfiesNewConstraint` now accepts `Enum` types and rejects arrays, interfaces, and delegates instead of closing open-generic handlers/behaviors over them (`CS0310`); `ModelBuilder.HasRequiredMembers` now walks the full `BaseType` hierarchy so derived classes inheriting `required` members without `[SetsRequiredMembers]` are not closed under `new()` (`CS9040`), and rejects `abstract` types with `[SetsRequiredMembers]`.
- **Source Generator — incremental cache invalidation & symbol-based keys:** `SimpleMediatorGenerator` now fingerprints constructor attributes (e.g. `[SetsRequiredMembers]`), `required` properties/fields, and semantically evaluated constant attribute arguments (e.g. `[assembly: GenerateSimpleMediatorModule(ModuleNames.Name)]` referencing a `const` in another syntax tree) so incremental builds recompute on edits; `ModelBuilder` replaces string-keyed lookup dictionaries with `SymbolEqualityComparer`-based keys.
- **Core — reverse-order disposal of custom-mapped open-generic handlers:** `OpenGenericHandlerDisposer` (`ScopedOpenGenericHandlerDisposer` / `SingletonOpenGenericHandlerDisposer`) is now resolved after handler activation so Microsoft DI's reverse-order disposal tears down `Scoped` and `Singleton` custom-mapped open-generic handlers before the constructor dependencies they captured; synchronous disposal prefers `IDisposable` over `IAsyncDisposable` (matching Microsoft DI), and `TrackOrDispose` immediately disposes newly created instances if the provider is disposed concurrently.
- **Registration — closed handler lifetime conflicts & early `ValidateSimpleMediator()` intent:** `ServiceRegistrationIndex.TryAddEnumerable` now throws `InvalidOperationException` when modular `AddSimpleMediator` calls register the same closed handler/service implementation with conflicting lifetimes; calling `services.ValidateSimpleMediator()` before `AddSimpleMediator` persists validation intent via a singleton marker so subsequent `AddSimpleMediator` calls honour it.
- **Registration — `KeyedService.AnyKey` fallback & alpha-equivalent open-generic overlap detection:** `MediatorRegistrationValidator.FindDescriptors` and `FindClosedGenericOverrides` now support `KeyedService.AnyKey` fallbacks following Microsoft DI's resolution precedence; `CanonicalizeInterfacePattern` normalizes type parameters by first occurrence in the interface pattern so alpha-equivalent overlapping open-generic handlers are detected regardless of handler type-parameter declaration order.
- **Generated mode — trim/AOT-safe `ValidateOnBuild` validation:** `GeneratedMediatorRegistration.Register` now runs `MediatorRegistrationValidator.ValidateGenerated`, validating duplicate closed request/stream handlers, concrete implementation activation rules, and basic open-generic descriptor shapes while remaining fully trim- and NativeAOT-safe.
- **Telemetry — stream `GetAsyncEnumerator` & `DisposeAsync` error/cancellation recording:** `SimpleMediatorDiagnostics.TraceStreamAsync` now records errors and cancellations raised by `GetAsyncEnumerator` and `IAsyncEnumerator<T>.DisposeAsync` on the active span and `mediator.stream.duration` histogram while propagating `DisposeAsync` exceptions to the caller.
- **Outbox — latency-compensated lease renewal, lease-loss cancellation, and resilient `RetryDelayProvider`:** `OutboxDispatcherService` schedules queued and active renewals from `lastRenewedAtUtc` (subtracting renewal latency so cadence cannot drift past `LeaseDuration`), keeps the heartbeat active through deserialization, publication, and finalization, cancels dispatch immediately on lease loss without misclassifying lease-loss cancellation as a dispatch failure, avoids publishing after shutdown or lease loss, and falls back to `OutboxOptions.RetryDelay` with a warning log (`RetryDelayProviderFailed`) if `RetryDelayProvider` throws.

### Changed
- **Performance (Startup — reflection-based validation):** `MediatorRegistrationValidator.ValidateConcreteImplementations` now validates `[ActivatorUtilitiesConstructor]` uniqueness and unsupported constructor parameter shapes directly via reflection instead of compiling and discarding an `ActivatorUtilities.CreateFactory` expression tree for every closed handler/behavior on every `AddSimpleMediator` call.
- **Performance (Startup — $O(N)$ source-generated registration):** `GeneratedMediatorRegistry` now deduplicates handlers and behaviors in $O(1)$ via `HashSet` and indexes handlers by `Assembly` (`HandlersByAssembly`), eliminating $O(N^2)$ list scans and $O(A \cdot H)$ cross-assembly filtering during `AddSimpleMediatorGenerated`.
- **Performance (Runtime hot path — `Mediator`, `Send`, `Publish`, and `OpenGenericLifetimeStore`):**
  - `Mediator` now resolves `MediatorRuntimeCache` first and reuses its `EffectiveConfiguration`, cutting a redundant DI lookup on every transient `IMediator`/`ISender`/`IPublisher` resolution, and skips `ThrowHelper.ThrowIfNull` for value-type (`struct`) notifications in `Publish<TNotification>` to avoid boxing.
  - `RequestHandlerWrapperImpl.HandleFastPath` invokes single `IValueTaskRequestHandler<TRequest, TResponse>` instances directly when dispatched through `Send()`, avoiding per-call `ValueTaskRequestHandlerAdapter` allocations.
  - `NotificationHandlerWrapperImpl` adds a handler-count probe (zero-DI short-circuit for 0 handlers, `GetService<T>()` for 1 handler), a single-behavior fast path, and allocation-minimal step classes (`TerminalNotificationStep`, `NotificationBehaviorStep`) in place of nested closures.
  - `OpenGenericLifetimeStore` now stores cached instances in a `ConcurrentDictionary`, making concurrent reads on `OpenGenericSingletonLifetimeStore` lock-free.

## [4.4.0] - 2026-11-30

### Added
- **Stream OpenTelemetry diagnostics (`mediator.stream.duration`):** when `SimpleMediatorOptions.EnableTelemetry` is enabled (`net8.0` / `net10.0`), `CreateStream` now emits an `Activity` on `"SimpleMediator"` and records enumeration duration and outcome (`ok`, `canceled`, `error`) to the `mediator.stream.duration` histogram.
- **`OutboxOptions.PulseOnEnqueue` & `OutboxOptions.RetryDelayProvider`:** added `PulseOnEnqueue` (default `true`; set to `false` when `EnqueueAsync` participates in an uncommitted database transaction and pulse `IOutboxSignal` after commit instead) and `RetryDelayProvider` (`Func<OutboxLease, Exception, TimeSpan>?`) for custom retry backoff strategies such as exponential backoff with jitter.
- **Value-type (`struct`) and multi-constructor handler support across registration modes:** closed, custom-mapped open-generic (`IRequestHandler<,>`, `IValueTaskRequestHandler<,>`, `IStreamRequestHandler<,>`), and source-generated (`AddSimpleMediatorGenerated`) registrations now support `struct` handlers/behaviors and multi-constructor classes (disambiguated using Microsoft DI's superset-constructor rules, optional parameters, and `[FromKeyedServices]`).
- **Expanded `ValidateSimpleMediator()` open-generic conflict detection:** startup conflict validation now also catches duplicate open-generic registrations, unconstrained native open-generic handlers overlapping other open-generic handlers, and single custom-mapped open-generic handlers implementing both `IRequestHandler<,>` and `IValueTaskRequestHandler<,>` for the same request pattern.
- **Allocation regression coverage for the dispatch fast path (`AllocationRegressionTests`):** three safety tests assert that a warmed `Send`, `Publish` (sequential, synchronous handlers) and `SendValueTask` allocate zero bytes per call — measured over 10,000 calls after a 5,000-call warmup, so a single stray allocation averages away while a per-call regression (56 bytes/call) cannot. A reintroduced per-dispatch allocation now fails the suite instead of only showing up in a benchmark run.
- **`WrapperCache_DoesNotReRunTheFactoryAfterPublication`:** pins the single-flight guarantee in the window that follows publication — a thread that missed the resolved dictionary and only then finds the initialization `Lazy` already removed must observe the winner rather than run the factory a second time. Covered by 2,000 cold-cache rounds with 4 concurrent racers per key.

### Fixed
- **Source Generator — incremental caching crash (`CS8785`) & `SyntaxTree` retention:** replaced `Diagnostic`/`Location` instances in `RegistrationModel` with value-equatable `ReportedDiagnostic` records and decoupled diagnostic emission from source emission, preventing `ArgumentException` (`CS8785`) and stale `SyntaxTree` memory retention when editing method bodies in files with active generator diagnostics while preserving `#pragma warning disable` suppressions.
- **Source Generator — multi-project `[GenerateSimpleMediatorModule]` open generics & `SMG002`/`CS0122` edge cases:** host projects referencing `[GenerateSimpleMediatorModule]` assemblies now close accessible open-generic handlers from those modules over host-defined message types and detect `SMG001` duplicate handlers across module boundaries; closed/open-generic handlers and behaviors referencing private nested or generic-container types (`Outer<T>.Inner`) report `SMG002` cleanly instead of emitting uncompilable code (`CS0122`); `CompilationReference` fingerprinting walks only structural declarations rather than descending into method bodies.
- **Streaming — `Transient` custom open-generic lifecycle & `CancellationToken` propagation:** `StreamRequestHandlerWrapper` now defers `Transient` custom open-generic handler instantiation to each `GetAsyncEnumerator` call and disposes it per enumeration (fixing resource leaks on unenumerated streams and `ObjectDisposedException`/double-dispose on re-enumeration), and combines the `CreateStream` token with the `.WithCancellation(...)` enumerator token across the entire `IStreamPipelineBehavior` chain.
- **Core — per-container wrapper cache isolation, `OpenGenericLifetimeStore`, and telemetry on synchronous throws:** `MediatorRuntimeCache` isolates wrapper probe states across multiple `ServiceProvider` instances built from the same or cloned `IServiceCollection`; `OpenGenericLifetimeStore` keys instances by `(ServiceKind, Implementation, Request, Response)` and avoids thread-pool hops on synchronous `Dispose()` while guarding `DisposeAsyncSync` against both `SynchronizationContext` and non-default `TaskScheduler` deadlocks; `TraceRequestAsync` and `TraceNotificationAsync` invoke pipelines lazily so synchronous throws before the first `await` are recorded on the active span; `MediatorRegistrationValidator` unifies open-generic dependency patterns before flagging closed overrides; `BoundedFactoryCache` synchronizes recency tracking (`_lastNode`) without unsynchronized `LinkedList.Last` reads.
- **Outbox — lease renewal continuity, `DbException` cancellation race, batch claiming & signal race:** `OutboxDispatcherService` claims `_options.BatchSize` when `ClaimFullBatch = true`, synchronizes queued-lease heartbeats via per-lease gates (`SemaphoreSlim`), carries `lastRenewedAtUtc` from claim/queue into active dispatch so leases cannot expire across the handoff window, ignores non-`OperationCanceledException` driver errors (such as `SqlException`/`PostgresException`) raised when `heartbeatStop` cancels an in-flight `RenewLeaseAsync` after `PublishAsync` already succeeded (preserving `MarkProcessedAsync`), retries transient renewal failures while lease time remains, honours `MaxDegreeOfParallelism` across concurrent claim slots when `ClaimFullBatch = false`, uses `CancellationToken.None` on `MarkProcessedAsync`, and validates timer/retry bounds via `IValidateOptions<OutboxOptions>`; `OutboxSignal.WaitAsync` loops on `WaitToReadAsync`/`TryRead` to prevent spurious wakeups under concurrent readers.
- **Core — the dispatch fast path allocated a closure on every `Send`/`Publish`:** the telemetry branch of `RequestHandlerWrapperImpl.Handle`, `NotificationHandlerWrapperImpl.HandleTyped` and `StreamRequestHandlerWrapperImpl.Handle` captured the dispatch state in a lambda, so the compiler hoisted those methods' locals into a display class that was allocated unconditionally at method entry — 56 bytes per dispatch even with `EnableTelemetry` at its default `false`. The traced branch now lives in a dedicated `HandleWithTelemetry` method, so the closure is only created when telemetry is active; tracing behaviour, span names, tags and status are unchanged. Measured on a warmed fast path with a synchronous handler: `Send` 234 ns / 56 B → 165 ns / 0 B, `Publish` 157 ns / 56 B → 133 ns / 0 B per call. The README fast-path bullet now states the guarantee and names the test that asserts it.

### Changed
- **Performance (Lock-free primary-type `WrapperCache` fast path):** restored a lock-free `ConcurrentDictionary<Type, PrimarySlot>` lookup in `WrapperCache<TKey>.GetOrAddByPrimaryType` so standard single-response requests resolve their cached wrapper by `requestType` alone and fall back to `(requestType, responseType)` only for multi-contract request types.

## [4.3.0] - 2026-11-12

### Added
- **`IValueTaskRequestHandler<TRequest, TResponse>` & `SendValueTask`:** added `IValueTaskRequestHandler<in TRequest, TResponse>` in `SimpleMediator.Interfaces` and `SendValueTask<TResponse>` (both on `Mediator` and as an extension method on `ISender`), avoiding the `Task<TResponse>` heap allocation when a handler completes synchronously and no telemetry listener, pipeline behavior, or pre-/post-handler is in the way.
- Automatic adapter support for `IValueTaskRequestHandler` in standard `ISender.Send` dispatch and DI assembly scanning, including custom-mapped open generics such as `VtHandler<T> : IValueTaskRequestHandler<EchoRequest<T>, T>`. Custom-mapped ValueTask handlers follow the configured lifetime and are disposed through the existing lifetime stores.
- **Custom-mapped open-generic `IStreamRequestHandler<TRequest, TResponse>` support:** assembly scanning, `MediatorConfiguration.ResolveStreamOpenGeneric`, `StreamRequestHandlerResolver`, and startup conflict validation now support non-1:1 open-generic stream request handlers (e.g., `StreamEchoHandler<T> : IStreamRequestHandler<StreamEchoRequest<T>, T>`), honoring `Singleton`, `Scoped`, and `Transient` lifetimes (with automatic `IDisposable` / `IAsyncDisposable` cleanup at stream completion for `Transient` handlers).

### Fixed
- The source generator locates `RegisterAssembly`, `Add*Behavior`, and `Send`/`SendValueTask`/`CreateStream`/`Publish` arguments by parameter name and fingerprints all invocation arguments in its incremental pipeline, so static extension calls and named/reordered arguments are always discovered and recomputed on edits.
- Duplicate-handler validation in generated and reflection modes normalizes `IRequestHandler<,>` and `IValueTaskRequestHandler<,>` for the same request into one handler slot, including when a single custom-mapped open-generic class implements both interfaces for the same request.
- Assembly scanning no longer rejects custom-mapped `IValueTaskRequestHandler<,>` or `IStreamRequestHandler<,>` open generics, and explicitly rejects a handler that mixes native-compatible and custom-mapped request/stream-handler interfaces.
- Single-service fast-path probes in `RequestHandlerResolver`, `RequestHandlerWrapperImpl`, and `StreamRequestHandlerResolver` now demote to enumerable resolution when a trailing constrained open-generic registration causes `GetService<T>()` to return `null`.
- `OpenGenericLifetimeStore.GetOrAdd` now evaluates handler factories outside its internal lock using per-key single-flight `Lazy<object>` initialization and disposes any newly created instance if the store is disposed concurrently, preventing lock-order deadlocks with Microsoft DI and avoiding duplicate handler instantiation or resource leaks.
- `BehaviorOrderCache` now publishes its cached snapshot through a `volatile` reference for acquire/release memory safety on weak memory models (ARM64).
- `OutboxDispatcherService` now releases the lease via `IOutboxStore.MarkFailedAsync` when `MarkProcessedAsync` throws after notification publication, preventing messages from remaining locked until `LeaseDuration` expires without recording the error.

### Changed
- **Performance (Single-behavior fast path & zero array allocation):** when a request pipeline has exactly one registered `IPipelineBehavior`, `RequestHandlerWrapperImpl` resolves it directly via `GetService<T>()` rather than `GetServices<T>()`, eliminating Microsoft DI's per-request `T[1]` array allocation and avoiding permutation order cache lookups.
- **Performance (Dedicated single-behavior pipeline execution):** `RequestHandlerPipeline.ExecuteWithSingleBehavior` bypasses step loops and multiple delegate allocations when executing a single behavior without pre/post-handlers.
- **Performance (Simplified `WrapperCache` lookup & reference-type `ServiceRegistrationIndex`):** removed the duplicate `_byPrimaryType` dictionary from `WrapperCache<TKey>` in favor of direct `_resolved` lookup, and converted `ServiceRegistrationIndex` from a mutable `struct` to a `sealed class` to eliminate `ValueType.Equals` boxing.
- **Packaging:** switched NuGet license metadata from `<PackageLicenseFile>LICENSE</PackageLicenseFile>` to `<PackageLicenseExpression>MIT</PackageLicenseExpression>` (while still packing `LICENSE`) for automated enterprise SCA compatibility.

## [4.2.1] - 2026-11-03

### Changed
- **Performance (Single-service DI resolution after initial probe):** `RequestHandlerResolver` and `StreamRequestHandlerResolver` validate handler uniqueness via `GetServices<...>()` and custom open-generic matching on the first request for a given `(TRequest, TResponse)` pair, and thereafter resolve single closed DI handlers directly via `GetService<T>()`. This eliminates the per-call `T[1]` array allocation from `GetServices<T>()` and avoids custom open-generic cache lookups for closed requests.
- **Performance (Unified fast-path state & synchronous `HandleCore` in `RequestHandlerWrapperImpl`):** consolidated the per-wrapper probe flags into a single `_fastPathState` flag so closed requests still take `HandleFastPath` when custom open-generic handlers are registered elsewhere in the application or when OpenTelemetry tracing is enabled; converted `HandleCore` to a synchronous method for non-owned handler leases so requests with pipeline behaviors or pre/post-handlers return completed tasks directly without allocating an outer async state machine.
- **Performance (Zero-allocation synchronous notifications & zero-boxing for value-type notifications):** `NotificationHandlerWrapperImpl` now completes `PublishSequential` and `PublishParallel` synchronously (`Task.CompletedTask`) without allocating async state machines, `Task[]` arrays, or `Task.WhenAll` wrappers whenever all notification handlers complete synchronously; `Mediator.Publish<TNotification>` dispatches value-type (`struct`) and concrete notifications through `HandleTyped(TNotification, ...)` without boxing to `INotification`.
- **Performance (Reduced pipeline closure, delegate, and state-machine allocations):** `RequestHandlerPipeline.ExecuteWithBehaviors`, `NotificationHandlerWrapperImpl.ExecuteWithBehaviors`, and `StreamRequestHandlerWrapperImpl.Handle` invoke the outermost pipeline behavior directly instead of wrapping it in an extra closure and delegate, replace nested compiler-generated DisplayClass closures in `RequestHandlerPipeline.ExecuteWithBehaviors` with flat minimal step objects (`TerminalHandlerStep`, `PrePostHandlerStep`, `BehaviorPipelineStep`), omit the innermost async state machine when no pre- or post-handlers are registered, and iterate `IReadOnlyList<T>` pre/post-handler collections by index rather than `foreach` to avoid boxed array enumerators.
- **Performance (JIT-inlinable `WrapperCache` hot path, primary-type lookup & `BoundedFactoryCache` lock avoidance):** `WrapperCache<TKey>` now serves resolved wrappers from a direct `ConcurrentDictionary<TKey, object>` fast path without `Lazy<object>` indirection or `try/catch` blocks on the hot path (retaining `Lazy<object>` only for single-flight initialization and removing it from `_entries` once published to `_resolved`) and resolves request/stream wrappers by `Type` alone (`GetOrAddByPrimaryType`) with automatic fallback to `(Type, Type)` only when a request class implements multiple `IRequest<TResponse>` interfaces; `BoundedFactoryCache<TKey, TValue>` skips lock acquisition and linked-list mutation when a hit is already the most recently used entry and defers `CacheEntry`/`Lazy<TValue>` allocation until a confirmed cache miss.
- **Performance (Closure-free custom open-generic lifetime activation & single-read `BehaviorOrderCache` fallback):** `OpenGenericLifetimeStore.GetOrAdd` now accepts `(ObjectFactory, IServiceProvider)` directly to avoid allocating a `Func<object>` closure and delegate on every `Singleton` or `Scoped` custom open-generic handler resolution; `BehaviorOrderCache` reuses already-inspected behavior orders on a warm-cache mismatch instead of re-reading `behavior.Order` a second time during the same request.
- **Performance (Root-scope guard lookup reduction):** `ServiceProviderScopeFacts.IsRootProvider` short-circuits child scopes by comparing `serviceProvider.GetType()` against `scopeFactory.GetType()`, avoiding a second `GetService<IServiceProvider>()` lookup on every scoped `IMediator` resolution.
- **Performance (Outbox fast path & pooled channel waiting):** `OutboxDispatcherService.DispatchLeasedMessageAsync` skips creating the heartbeat `CancellationTokenSource`, lease-renewal timer loop, and `Task.WhenAny` when `PublishAsync` completes synchronously; `OutboxSignal.WaitAsync` awaits the channel reader's `ValueTask<bool>` directly with a timeout-backed token instead of allocating a `Task` via `.AsTask()` and `Task.WhenAny`.
- **Performance (Cached OpenTelemetry tags & metadata):** `SimpleMediatorDiagnostics` caches per-type `Name`, `FullName`, and `KeyValuePair<string, object?>` metric tags in a static generic `TelemetryMetadata<T>` holder.
- **Performance ($O(N)$ startup registration & boxing-free incremental source generation):** `ServiceCollectionExtensions`, `MediatorAssemblyScanner`, and `GeneratedMediatorRegistration` index existing `(ServiceType, ImplementationType)` registrations in a `ServiceRegistrationIndex` dictionary to avoid $O(N^2)$ linear `TryAddEnumerable` scans across large handler/behavior sets while preserving standard `TryAddEnumerable` handling for factory/instance registrations; `SimpleMediatorGenerator` fingerprints declaration headers and candidate invocations so `BuildModel` is not re-executed on unrelated method-body edits, and `ModelBuilder` iterates `ImmutableArray<INamedTypeSymbol>` directly without LINQ enumerator boxing.

## [4.2.0] - 2026-10-18

### Added
- **Provider-agnostic transactional outbox package (`s4ndr0ne.SimpleMediator.Outbox`):** scoped `IOutboxPublisher`, hosted `OutboxDispatcherService`, application-owned persistence (`IOutboxStore`) and reflection-free serialization (`IOutboxSerializer` / `OutboxDispatchable<TNotification>`), configurable retry/lease settings (`OutboxOptions`), active lease renewal with per-claim fencing tokens (`OutboxLease`), immediate wakeup signaling (`IOutboxSignal`), and optional batch claiming (`ClaimFullBatch`) with bounded concurrency (`MaxDegreeOfParallelism`).
- **Async streaming (`IStreamRequest<TResponse>`):** `ISender.CreateStream<TResponse>` returning `IAsyncEnumerable<TResponse>`, handled by `IStreamRequestHandler<TRequest, TResponse>` and wrapped by ordered `IStreamPipelineBehavior<TRequest, TResponse>` (`options.AddStreamBehavior`), with full Source Generator and Native AOT support.
- **Notification middleware & custom publish strategies:** `INotificationBehavior<TNotification>` (`options.AddNotificationBehavior`) for cross-cutting notification pipelines, and `INotificationPublisher` to override the built-in `Sequential`/`Parallel` dispatch strategy via DI.
- **Built-in OpenTelemetry diagnostics (`SimpleMediatorDiagnostics`):** opt-in `ActivitySource` (`"SimpleMediator"`) and `Meter` (`mediator.request.duration` and `mediator.notification.duration` histograms) enabled via `options.EnableTelemetry = true`, with zero overhead when disabled or unlistened.
- **Multi-project source-generator modules (`[GenerateSimpleMediatorModule]`):** assembly-level attribute instructing `s4ndr0ne.SimpleMediator.SourceGenerator` to emit a public module registration helper so referenced assemblies can register `internal` handlers and behaviors without reflection.
- NuGet consumer smoke coverage with an isolated package cache, and release-version validation for the outbox package.

### Changed
- **Fast-path dispatch & allocation optimizations:** `RequestHandlerPipeline`, `RequestHandlerWrapper`, and `NotificationHandlerWrapper` probe on first execution whether pre-handlers, post-handlers, or pipeline behaviors are registered and skip `GetServices<...>()` allocations and async state machines on subsequent calls when none exist; `BehaviorOrderCache` caches behavior ordering per closed pipeline.

### Fixed
- The outbox dispatcher claims one message at a time by default so later messages do not lose their leases while waiting behind a slow notification handler; active leases are renewed with per-claim fencing tokens.
- Dependency-resolution failures no longer terminate the outbox dispatcher, and failures while marking a successfully published message as processed are distinguished from dispatch failures.
- Repeated `AddSimpleMediatorOutbox` calls now compose through the Options pattern instead of mutating a shared instance; invalid dispatcher options surface as `OptionsValidationException` on resolution; retry tests compare timestamps captured at failure time instead of test completion time.
- `MediatorRegistrationValidator` and `OpenGenericLifetimeStore` now ignore keyed service descriptors (`IsKeyedService`) when inspecting non-keyed handler and dependency registrations.

## [4.1.0] - 2026-09-26

### Added
- **netstandard2.0 target** alongside `net8.0` and `net10.0`, for legacy consumers (.NET Framework 4.7.2+, .NET Core 2.x). `IAsyncDisposable`/`ValueTask` flow transitively via `Microsoft.Bcl.AsyncInterfaces` on that target only; the public API surface is identical across targets, with one documented difference: `IOrderedPipelineBehavior.Order` and `IRequestExceptionHandler<,>.Order` have no default interface implementation on netstandard2.0 (not supported by the runtime), so implementers must declare the property — returning `0` reproduces the default.
- SDK pinning via `global.json` (10.0.400, `latestFeature` roll-forward), honored by CI.
- Central package versioning via `Directory.Packages.props` with transitive pinning.
- Dependabot for NuGet and GitHub Actions, weekly, with grouped updates (test stack, Microsoft.Extensions, analyzers/packaging, benchmarks).
- `NuGet.config` locked to nuget.org with package source mapping, so machine-level private feeds cannot enter resolution (dependency-confusion protection).
- Repository governance: `CODEOWNERS`, pull request template, bug/feature issue forms, `SECURITY.md` (private vulnerability reporting, supported versions) and `CONTRIBUTING.md` (layout, build/test commands, conventions, release process).
- Trim/AOT analysis for the library: `IsAotCompatible` on `net8.0`/`net10.0`. Every internal reflection path is now annotated (`[DynamicallyAccessedMembers]` for metadata-only access, `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` where generic types are closed at runtime), so trim/AOT warnings surface only at consumer call sites.
- **Native AOT support via a source generator:** new opt-in package `s4ndr0ne.SimpleMediator.SourceGenerator` (depends on the runtime package at the same version). It discovers requests, notifications, handlers, pre/post/exception handlers and behaviors at compile time and emits `AddSimpleMediatorGenerated(...)`, a drop-in replacement for `AddSimpleMediator(...)` taking the same `SimpleMediatorOptions`. Dispatch wrappers are pre-generated and open-generic handlers/behaviors are closed at compile time, so void (`Unit`) and value-type responses work under Native AOT with no trim/AOT warnings. Registration semantics match assembly scanning (`RegisterAssembly` order and filters, `AddBehavior` order, lifetimes, `ValidateOnBuild`). Diagnostics `SMG000`–`SMG006` report duplicate handlers, inaccessible types, open-generic call sites and non-constant `RegisterAssembly`/`AddBehavior` arguments. Requires Roslyn 4.8+ (.NET 8 SDK / Visual Studio 17.8).
- A `Mediator` constructed directly takes the source-generated dispatch table from the provider it is given, and `AddSimpleMediatorGenerated()` without options registers only that table, so manually registered handlers work under Native AOT. Under Native AOT, constructing `Mediator` from a provider without any SimpleMediator registration now throws `InvalidOperationException` with guidance at construction, instead of `NotSupportedException` on the first value-type request (that scenario was never supported under AOT; JIT behavior is unchanged).
- `SimpleMediator.Generated` namespace (`GeneratedMediatorRegistry`, `GeneratedMediatorRegistration`): the trim-safe runtime hooks called by generated code. Public for the generator's use only; not intended to be called directly.
- `samples/SimpleMediator.AotSample` and an `aot-smoke` CI job that publishes it with Native AOT through `AddSimpleMediatorGenerated`, fails on any trim/AOT warning, and runs the self-checking native binary (request/response, `Unit`, value types, open generics, behaviors, pre/post handlers, notifications, exception handlers) as a blocking check.
- `eng/verify-package.sh` also verifies the generator package from a clean consumer: only the generator package is referenced, the build runs the trim/AOT analyzers with warnings as errors, and generated dispatch is exercised end to end.

### Changed
- Trim/AOT annotations moved from the dispatch APIs to the composition root. `ISender.Send`, `IPublisher.Publish` and the public `Mediator` methods are no longer annotated, because dispatch is AOT-safe when the container was composed with `AddSimpleMediatorGenerated`; `AddSimpleMediator` and `ValidateSimpleMediator` keep `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`. `Send`/`Publish` call sites no longer produce `IL2026`/`IL3050`. A custom `ISender`/`IPublisher`/`IMediator` implementation that annotated its own `Send`/`Publish` with `[RequiresUnreferencedCode]`/`[RequiresDynamicCode]` now gets `IL2046`/`IL3051` (annotation mismatch) in trimming-enabled builds and should drop those attributes. Warning-only; no binary or source break.
- `ValidateSimpleMediator` is now annotated with `[RequiresUnreferencedCode]` in addition to `[RequiresDynamicCode]`, reflecting that it inspects handler types via reflection. Warning-only; no API change.
- `SimpleMediatorOptions.AddBehavior(Type)` declares `[DynamicallyAccessedMembers(Interfaces | PublicConstructors)]` on its parameter. `typeof(...)` arguments are unaffected; trimming-enabled callers passing a non-constant `Type` get an `IL2067` warning. Warning-only; no API change.
- Repository layout: library-only `src/`; tests moved to `tests/` (`SimpleMediator.Tests`, `SimpleMediator.IntegrationTests`, `SimpleMediator.SafetyTests`), the console demo to `samples/SimpleMediator.Console`, and the benchmarks project added to the solution. Solution folders now mirror the directory layout.
- Internal namespaces now match their folders (`SimpleMediator.Configuration`, `SimpleMediator.Infrastructure`); the public API namespaces are unchanged, and the three public configuration types moved to the project root because their namespace is `SimpleMediator`.

## [4.0.0] - 2026-09-25

### Changed
- **BREAKING (binary):** `Send` and `Publish` moved from `IMediator` to `ISender` / `IPublisher`. Source code that calls or implements `IMediator` compiles unchanged, but assemblies compiled against an earlier version must be recompiled (a call through `IMediator` now binds to the base interface member). Mocks that set up `IMediator.Send` still work; code that depends on `ISender` must be given a mock of `ISender`.
- `IOrderedPipelineBehavior.Order` is now a default interface member defaulting to `0`, matching `IRequestExceptionHandler<,>.Order`. Both ordering contracts now behave identically, and a behavior may omit `Order`.
- Native-compatible open-generic request handlers (`Handler<TRequest, TResponse> : IRequestHandler<TRequest, TResponse>`) are registered as ordinary open-generic DI services and follow `DefaultLifetime` with container-managed disposal. Only custom-mapped handlers (e.g. `EchoHandler<T> : IRequestHandler<EchoRequest<T>, T>`) use SimpleMediator's own activation, and they now follow `DefaultLifetime` as documented instead of always being transient. Handler decoration remains unsupported; use `IPipelineBehavior<,>` for cross-cutting concerns.
- The README documents actual behaviour: the scope contract, the real open-generic lifetime matrix, exactly which failures reach an exception handler, assembly-scanning rules, the true per-`Send` cost, AOT/trimming build impact for consumers, and a known-limitations list.
- **BREAKING:** pipeline behaviors with equal `Order` now run in registration order (FIFO): the first registered behavior is outermost and runs first, matching MediatR / ASP.NET Core middleware semantics. Previously the last registered behavior ran first (LIFO, an artifact of `OrderByDescending` + `Aggregate`). With distinct `Order` values the execution order is unchanged. If you relied on the LIFO tie-break, either assign distinct `Order` values or swap your `AddBehavior` registration order.
- `IPipelineBehavior.Order` documentation now states the FIFO tie-break contract explicitly.
- The default language version is now SDK-controlled (`LangVersion=default`) for reproducible framework-aligned compilation.
- Native AOT and trimming are explicitly out of scope; classic JIT execution is the supported deployment model.
- Documentation now explicitly distinguishes assembly-scanned handlers from pipeline behaviors, which must be registered with `AddBehavior`, and documents the required request/operation scope for long-running applications.
- Parallel notification dispatch now rethrows the original exception for a single failed handler and reserves `AggregateException` for multiple failures.
- Once `ValidateOnBuild` is enabled or validation is requested explicitly, subsequent modular `AddSimpleMediator` calls keep validating the accumulated registration set.
- Assembly scanning now uses a stable type-name order so module composition does not depend on reflection enumeration order.

### Added
- `ISender` (request/response) and `IPublisher` (notifications) interfaces. `IMediator` now derives from both, and `AddSimpleMediator` registers `ISender` and `IPublisher` as transient services that forward to the `IMediator` registration.
- README section documenting that only Microsoft.Extensions.DependencyInjection is a supported container.
- `SimpleMediatorOptions.RequireScopedMediator` (default `true`): resolving `IMediator` from the root service provider now throws `MediatorScopeException` instead of silently promoting every scoped dependency to a process-wide singleton.
- `IServiceScopeFactory.CreateMediatorScope()` / `IServiceProvider.CreateMediatorScope()`: creates a scope and the mediator resolved from it as one disposable handle, for background services, hosted services, and queue consumers.
- `SimpleMediatorOptions.RegisterAssembly(Assembly, Func<Type, bool>)`: excludes types from discovery. Registering the same assembly again narrows the accepted set rather than replacing the predicate.
- `RequestHandlerResolutionException` (derives from `InvalidOperationException`) for "no handler" / "multiple handlers". It is deliberately not offered to `IRequestExceptionHandler<,>`, because handler selection is a wiring defect rather than a request failure. Existing `catch (InvalidOperationException)` sites are unaffected.
- `SimpleMediator.SafetyTest` project pinning the scope, lifetime, ordering, and failure-routing contracts.
- .NET analyzers (all rules, warnings as errors) and public API analyzers to enforce API surface stability.
- Public AOT/trimming annotations on every mediator dispatch entry point, so unsupported runtime-code generation is reported whether the mediator is registered through DI or constructed directly.
- Single-flight creation for cached wrappers and open-generic resolution plans, preventing duplicate factory compilation under concurrent first use.
- NuGet metadata improvements, including SourceLink, copyright, release notes, and a non-transitive build props file.
- Clean package-consumer smoke testing and Generic Host integration tests covering scopes, concurrent mediation, async disposal, and sequential notifications.

### Fixed
- **CI:** the package smoke test (`eng/verify-package.sh`) resolved `IMediator` from the root provider and therefore failed with `MediatorScopeException`. It now resolves the mediator from a scope, uses `ISender`, and additionally asserts that root resolution is rejected.
- **Performance:** the request and notification wrapper caches are no longer bounded at 1024 entries with FIFO eviction. Applications dispatching more distinct request types than that kept evicting hot wrappers and rebuilding them on the next call. The caches are now unbounded (one entry per dispatched type), single-flight, and recover from a faulted creation. Wrappers are created with `Activator.CreateInstance` instead of a one-shot `Expression.Compile`.
- **Correctness:** singleton custom-mapped handler validation now reads lifetimes as Microsoft DI resolves them: the **last** non-keyed registration of a dependency (it used to read the first), every registration for an `IEnumerable<T>` dependency, and the open-generic registration for a dependency closed over the handler's type parameter such as `ILogger<Handler<T>>` (previously always rejected as unknowable). The `[ActivatorUtilitiesConstructor]` constructor is honoured; otherwise every public constructor is checked.
- **Correctness:** `RequireScopedMediator` across modular `AddSimpleMediator` calls was combined with a logical AND, so any module disabling it disabled it everywhere (the README claimed the opposite). A call that does not set it now keeps the earlier value, and conflicting explicit values throw `InvalidOperationException`.
- **Diagnostics:** a pipeline behavior that returns a `null` `Task` is now reported by name. The error used to name the innermost behavior regardless of which one returned `null`.
- **Correctness:** the root-mediator guard now also rejects `new Mediator(rootProvider)` constructed by hand; it previously only caught resolution through DI.
- **Correctness:** a `Singleton` custom-mapped open-generic request handler no longer captures the first request scope's provider. It is now built from the root provider, and a singleton custom handler that declares a `Scoped` or `Transient` constructor dependency is rejected during registration. Previously such a handler held — and handed out — a dependency from an already-disposed scope.
- **Correctness:** failures raised while *constructing* the request handler, a behavior, or a pre/post handler are now routed to `IRequestExceptionHandler<,>`. They used to escape the exception pipeline entirely, so a global catch-all silently missed missing-dependency and bad-configuration failures.
- **Correctness:** if the `IRequestExceptionHandler<,>` instances cannot themselves be resolved, the original request exception is rethrown instead of being replaced by the unrelated DI error.
- **Correctness:** an open generic handler nested inside a generic type (`Outer<T>.Handler<TU>`) is now skipped during scanning instead of aborting the whole composition root. Such a type can never be closed by any caller, so it no longer takes the application down at startup.
- **Correctness:** a handler, pre/post handler, or behavior that returns `null` instead of a `Task` now fails with an `InvalidOperationException` naming the handler instead of a bare `NullReferenceException`.
- **Correctness:** pipeline behavior and exception handler `Order` is read once per request and sorted from that snapshot, so an `Order` that changes between reads can no longer produce an inconsistent sort.
- **Startup:** registering the same pipeline behavior for the same request/response pair with conflicting lifetimes is reported instead of being silently resolved by `TryAddEnumerable` discard order.
- Removed the package build props file so installing SimpleMediator does not add a transitive global using to consumer projects.
- Faulted cache factory entries are evicted, allowing a later resolution attempt to retry after a transient failure.
- Reworked bounded cache eviction bookkeeping so failed factory entries cannot accumulate stale keys or evict live replacements.
- Open-generic handler mappings and concrete handler/behavior implementations now fail structural validation during registration when they cannot be activated by Microsoft DI, including scanned open-generic request handlers without a public constructor.

## [3.1.0] - 2026-07-21

### Fixed
- Cancellation handling: `OperationCanceledException` is treated as control flow, never offered to `IRequestExceptionHandler<,>`, and propagates straight to the caller.
- `Publish` in `Parallel` mode now surfaces `OperationCanceledException` itself (instead of an `AggregateException`) when every faulted handler throws one and the supplied token is cancelled.

### Added
- Open-generic request handler support with `OpenGenericMatcher` (type-argument inference covering nested generics and single-dimension arrays), per-request lifetime, and cached resolution plans.
- `MediatorConfiguration` runtime settings and `ValidateOnBuild` / `services.ValidateSimpleMediator()` fail-fast startup validation.
- `IRequestExceptionHandler<TRequest, TResponse>` with `Order` property and catch-all open-generic support.
- `NotificationPublishStrategy` (`Sequential` default / `Parallel`) for configurable notification dispatch.

## [3.0.0] - 2026-06-21

### Changed
- Updated .NET version compatibility targets (`net8.0` / `net10.0`).

### Fixed
- Error handling in the mediator pipeline.

## [2.1.0]

### Fixed
- Version metadata.

## [2.0.0]

### Added
- `IPipelineBehavior<TRequest, TResponse>` execution ordered by `Order` property (lower runs first / outermost), independent of registration order.

### Changed
- Refactored `Mediator` to use cached compiled expression trees for handler factory creation, improving performance and reducing memory usage.
- Request and notification handling now share the same `IServiceProvider` for correct scoped service resolution.

### Fixed
- Pipeline behavior registration, assembly scanning and handler cache bugs.

## [1.1.1]

### Fixed
- README corrections.

## [1.1.0]

### Added
- Pre/post request handler support (`IPreRequestHandler<,>` / `IPostRequestHandler<,>`).
- Enhanced cancellation token support in request handling.

## [1.0.1]

### Changed
- Upgraded target to .NET 10.
- Added symbol package (`snupkg`) publishing.
- Updated workflow permissions.

## [1.0.0] - Initial release

- Lightweight mediator pattern implementation built on `Microsoft.Extensions.DependencyInjection`.
