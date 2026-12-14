using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Infrastructure;

namespace SimpleMediator.Core;

/// <summary>
/// Caches one handler instance per closed (request, response) pair for a given lifetime.
/// Instances are always built from an explicitly supplied provider, never from an ambient one.
/// </summary>
internal abstract class OpenGenericLifetimeStore : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<(Type ServiceKind, Type Implementation, Type Request, Type Response), object> _instances = new();
    private Dictionary<(Type ServiceKind, Type Implementation, Type Request, Type Response), Lazy<object>>? _inFlight;
    private volatile bool _disposed;

    public object GetOrAdd(
        (Type ServiceKind, Type Implementation, Type Request, Type Response) key,
        Func<object> factory)
    {
        ThrowHelper.ThrowIfDisposed(_disposed, this);
        if (_instances.TryGetValue(key, out var existing))
        {
            ThrowHelper.ThrowIfDisposed(_disposed, this);
            return existing;
        }

        return GetOrAddSlow(
            key,
            () => new Lazy<object>(factory, LazyThreadSafetyMode.ExecutionAndPublication),
            out _);
    }

    public object GetOrAdd(
        (Type ServiceKind, Type Implementation, Type Request, Type Response) key,
        ObjectFactory factory,
        IServiceProvider serviceProvider,
        out bool created)
    {
        ThrowHelper.ThrowIfDisposed(_disposed, this);
        if (_instances.TryGetValue(key, out var existing))
        {
            ThrowHelper.ThrowIfDisposed(_disposed, this);
            created = false;
            return existing;
        }

        return GetOrAddSlow(
            key,
            () => new Lazy<object>(
                () => factory(serviceProvider, arguments: null),
                LazyThreadSafetyMode.ExecutionAndPublication),
            out created);
    }

    private object GetOrAddSlow(
        (Type ServiceKind, Type Implementation, Type Request, Type Response) key,
        Func<Lazy<object>> createLazy,
        out bool created)
    {
        Lazy<object>? lazy;
        lock (_gate)
        {
            ThrowHelper.ThrowIfDisposed(_disposed, this);
            if (_instances.TryGetValue(key, out var existing))
            {
                created = false;
                return existing;
            }

            _inFlight ??= new Dictionary<(Type ServiceKind, Type Implementation, Type Request, Type Response), Lazy<object>>();
            if (!_inFlight.TryGetValue(key, out lazy))
            {
                lazy = createLazy();
                _inFlight.Add(key, lazy);
            }
        }

        object createdInstance;
        try
        {
            createdInstance = lazy.Value;
        }
        catch
        {
            lock (_gate)
            {
                if (_inFlight is not null &&
                    _inFlight.TryGetValue(key, out var current) &&
                    ReferenceEquals(current, lazy))
                {
                    _inFlight.Remove(key);
                }
            }

            throw;
        }

        var disposeOrphan = false;
        lock (_gate)
        {
            var removedInFlight = _inFlight is not null &&
                                  _inFlight.TryGetValue(key, out var current) &&
                                  ReferenceEquals(current, lazy) &&
                                  _inFlight.Remove(key);

            if (_disposed)
            {
                disposeOrphan = removedInFlight;
            }
            else
            {
                if (_instances.TryGetValue(key, out var existing))
                {
                    // The single-flight lazy produced the instance already published by the
                    // winner; hand it back without disposing it (it is the same object).
                    created = false;
                    return existing;
                }

                _ = _instances.TryAdd(key, createdInstance);
                created = true;
                return createdInstance;
            }
        }

        if (disposeOrphan)
        {
            DisposeOrphanInstance(createdInstance);
        }

        ThrowHelper.ThrowIfDisposed(true, this);
        created = false;
        return null!;
    }

    private static void DisposeOrphanInstance(object instance)
    {
        // Match Microsoft DI's synchronous disposal order: IDisposable wins over IAsyncDisposable
        // when an instance implements both, so the synchronous path stays deterministic.
        switch (instance)
        {
            case IDisposable disposable:
                disposable.Dispose();
                break;
            case IAsyncDisposable asyncDisposable:
                DisposeAsyncSync(asyncDisposable);
                break;
        }
    }

    internal static void DisposeAsyncSync(IAsyncDisposable asyncDisposable)
    {
        if (SynchronizationContext.Current is not null ||
            !ReferenceEquals(TaskScheduler.Current, TaskScheduler.Default))
        {
            Task.Run(async () => await asyncDisposable.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            return;
        }

        var disposeTask = asyncDisposable.DisposeAsync();
        if (disposeTask.IsCompleted)
        {
            disposeTask.GetAwaiter().GetResult();
        }
        else
        {
            disposeTask.AsTask().GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        // Ownership of handler disposal belongs to the OpenGenericHandlerDisposer, which is
        // captured by DI *after* the handler's constructor dependencies so that reverse-order
        // disposal tears the handler down before the services it depends on. The store only
        // releases its cache here.
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _instances.Clear();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}

/// <summary>
/// Holds custom-mapped open-generic request handlers for the lifetime of a DI scope.
/// </summary>
/// <remarks>
/// Disposal of the handlers it caches is owned by <see cref="ScopedOpenGenericHandlerDisposer"/>,
/// which is resolved after the handler has been activated. That ordering matters because Microsoft
/// DI disposes scoped services in reverse creation order: the disposer (captured last) is disposed
/// before the handler's constructor dependencies (captured first), so the handler is torn down
/// before the services it captured.
/// </remarks>
internal sealed class OpenGenericScopedLifetimeStore : OpenGenericLifetimeStore
{
}

/// <summary>
/// Holds custom-mapped open-generic request handlers for the lifetime of the application.
/// </summary>
/// <remarks>
/// Because the container injects the <em>root</em> provider into a singleton, this store owns the
/// root provider and uses it to build every handler. Passing the request scope's provider here is
/// what previously let a singleton handler capture — and keep alive — a scoped dependency whose
/// scope was later disposed. The registration validator additionally rejects singleton custom
/// handlers that declare a scoped or transient constructor dependency.
/// </remarks>
internal sealed class OpenGenericSingletonLifetimeStore : OpenGenericLifetimeStore
{
    public OpenGenericSingletonLifetimeStore(IServiceProvider rootProvider)
        => RootProvider = rootProvider ?? throw new ArgumentNullException(nameof(rootProvider));

    public IServiceProvider RootProvider { get; }
}

/// <summary>
/// Owns disposal of custom-mapped open-generic handlers for one DI lifetime.
/// </summary>
/// <remarks>
/// The disposer is registered as a transient service so that a fresh instance is captured by the
/// container <em>after</em> each handler's constructor dependencies. Reverse-order scope disposal
/// therefore disposes the handler before those dependencies, which is what Microsoft DI does for a
/// container-owned service. One disposer instance tracks the handlers created from a single
/// activation, and is disposed together with the scope (scoped lifetime) or the root provider
/// (singleton lifetime).
/// </remarks>
internal abstract class OpenGenericHandlerDisposer : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<object> _instances = new();
    private bool _disposed;

    /// <summary>Takes ownership of <paramref name="instance"/> and disposes it with the scope.</summary>
    public void Track(object instance)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _instances.Add(instance);
                return;
            }
        }

        // The scope was disposed before the handler could be tracked: dispose it immediately so
        // the instance does not leak.
        DisposeInstance(instance);
    }

    /// <summary>
    /// Resolves <typeparamref name="TDisposer"/> from <paramref name="provider"/> and tracks
    /// <paramref name="instance"/>. If the provider is already disposed (for example due to
    /// concurrent scope disposal), <paramref name="instance"/> is disposed immediately so it does
    /// not leak.
    /// </summary>
    internal static void TrackOrDispose<TDisposer>(IServiceProvider provider, object instance)
        where TDisposer : OpenGenericHandlerDisposer
    {
        if (instance is not (IDisposable or IAsyncDisposable))
        {
            return;
        }

        try
        {
            provider.GetRequiredService<TDisposer>().Track(instance);
        }
        catch
        {
            DisposeInstance(instance);
            throw;
        }
    }

    public void Dispose()
    {
        object[] instances;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_instances.Count == 0) return;
            instances = _instances.ToArray();
            _instances.Clear();
        }

        List<Exception>? disposalExceptions = null;
        // Reverse creation order, matching DI's own disposal order.
        for (var i = instances.Length - 1; i >= 0; i--)
        {
            try
            {
                switch (instances[i])
                {
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                    case IAsyncDisposable asyncDisposable:
                        OpenGenericLifetimeStore.DisposeAsyncSync(asyncDisposable);
                        break;
                }
            }
            catch (Exception exception)
            {
                (disposalExceptions ??= new List<Exception>()).Add(exception);
            }
        }

        ThrowIfDisposalFailed(disposalExceptions);
    }

    public async ValueTask DisposeAsync()
    {
        object[] instances;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_instances.Count == 0) return;
            instances = _instances.ToArray();
            _instances.Clear();
        }

        List<Exception>? disposalExceptions = null;
        for (var i = instances.Length - 1; i >= 0; i--)
        {
            try
            {
                switch (instances[i])
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch (Exception exception)
            {
                (disposalExceptions ??= new List<Exception>()).Add(exception);
            }
        }

        ThrowIfDisposalFailed(disposalExceptions);
    }

    private static void DisposeInstance(object instance)
    {
        switch (instance)
        {
            case IDisposable disposable:
                disposable.Dispose();
                break;
            case IAsyncDisposable asyncDisposable:
                OpenGenericLifetimeStore.DisposeAsyncSync(asyncDisposable);
                break;
        }
    }

    private static void ThrowIfDisposalFailed(List<Exception>? disposalExceptions)
    {
        if (disposalExceptions is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(disposalExceptions[0]).Throw();
        }

        if (disposalExceptions is { Count: > 1 })
        {
            throw new AggregateException(
                "One or more open-generic request handlers failed during disposal.",
                disposalExceptions);
        }
    }
}

/// <summary>Disposer for handlers created inside a DI scope.</summary>
internal sealed class ScopedOpenGenericHandlerDisposer : OpenGenericHandlerDisposer
{
}

/// <summary>Disposer for handlers created from the root provider.</summary>
internal sealed class SingletonOpenGenericHandlerDisposer : OpenGenericHandlerDisposer
{
}
