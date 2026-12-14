using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using SimpleMediator.Interfaces;

namespace SimpleMediator.SourceGenerator.Tests;

/// <summary>
/// Runs the generator over in-memory compilations to cover diagnostics and language-version
/// compatibility of the generated code.
/// </summary>
public sealed class GeneratorDriverTests
{
    private const string Usings = """
        using System;
        using System.Reflection;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using SimpleMediator;
        using SimpleMediator.Interfaces;

        """;

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(IMediator).Assembly.Location)
            .Append(typeof(IServiceCollection).Assembly.Location)
            .Distinct(StringComparer.Ordinal);
        return [.. paths.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))];
    });

    private static GeneratorResult Run(string source, LanguageVersion languageVersion = LanguageVersion.Latest)
    {
        var parseOptions = new CSharpParseOptions(languageVersion);
        var compilation = CSharpCompilation.Create(
            "GeneratorInput",
            [CSharpSyntaxTree.ParseText(Usings + source, parseOptions)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        var registrations = driver.GetRunResult().Results
            .SelectMany(result => result.GeneratedSources)
            .FirstOrDefault(generated => generated.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText?.ToString() ?? string.Empty;

        return new GeneratorResult(
            diagnostics,
            [.. output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)],
            registrations);
    }

    private sealed record GeneratorResult(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<Diagnostic> CompilationErrors,
        string Registrations)
    {
        public IEnumerable<string> Ids => GeneratorDiagnostics.Select(diagnostic => diagnostic.Id);
    }

    private const string Composition = """
        public static class Composition
        {
            public static void Compose(IServiceCollection services)
            {
                services.AddSimpleMediatorGenerated(o => o.RegisterAssembly(typeof(Composition).Assembly));
            }
        }

        """;

    [Fact]
    public void Generated_code_compiles_as_CSharp_7_3()
    {
        // Every construct below is C# 7.3; so must be everything the generator adds.
        var result = Run(Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class PingHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) { return Task.FromResult(1); }
            }
            public sealed class Box<T> : IRequest<T> { }
            public sealed class BoxHandler<T> : IRequestHandler<Box<T>, T>
            {
                public Task<T> Handle(Box<T> request, CancellationToken cancellationToken) { return Task.FromResult(default(T)); }
            }
            public sealed class Noise : INotification { }
            public sealed class NoiseHandler<TNotification> : INotificationHandler<TNotification> where TNotification : INotification
            {
                public Task Handle(TNotification notification, CancellationToken cancellationToken) { return Task.CompletedTask; }
            }
            public static class Usage
            {
                public static Task<int> Run(ISender sender) { return sender.Send(new Box<int>()); }
            }
            """, LanguageVersion.CSharp7_3);

        Assert.Empty(result.CompilationErrors);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("registry.AddHandler<global::SimpleMediator.Interfaces.IRequestHandler<global::Box<int>, int>, global::BoxHandler<int>>(typeof(global::BoxHandler<>));", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddHandler<global::SimpleMediator.Interfaces.INotificationHandler<global::Noise>, global::NoiseHandler<global::Noise>>(typeof(global::NoiseHandler<>));", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddRequest<global::Ping, int>();", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_request_handlers_are_reported()
    {
        var result = Run(Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class FirstHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
            }
            public sealed class SecondHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(2);
            }
            """);

        Assert.Contains("SMG001", result.Ids);
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Value_task_handlers_are_registered_and_conflicts_are_reported()
    {
        var result = Run(Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class TaskHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken token) => Task.FromResult(1);
            }
            public sealed class ValueHandler : IValueTaskRequestHandler<Ping, int>
            {
                public ValueTask<int> Handle(Ping request, CancellationToken token) => new ValueTask<int>(2);
            }
            """);

        Assert.Contains("SMG001", result.Ids);
        Assert.Contains("registry.AddHandler<global::SimpleMediator.Interfaces.IValueTaskRequestHandler<global::Ping, int>, global::ValueHandler>", result.Registrations, StringComparison.Ordinal);
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Value_task_send_discovers_generic_requests_in_extension_and_static_calls()
    {
        var result = Run(Composition + """
            public sealed class Box<T> : IRequest<T> { }
            public static class Usage
            {
                public static ValueTask<int> Reduced(ISender sender) => sender.SendValueTask(new Box<int>());
                public static ValueTask<string> Static(ISender sender) => SenderExtensions.SendValueTask(sender, new Box<string>());
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("registry.AddRequest<global::Box<int>, int>();", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddRequest<global::Box<string>, string>();", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Requests_passed_with_named_arguments_are_still_discovered()
    {
        var result = Run(Composition + """
            public sealed class Box<T> : IRequest<T> { }
            public sealed class Ping : IRequest<int> { }
            public sealed class Notice : INotification { }
            public static class Usage
            {
                public static Task<int> Named(ISender sender) => sender.Send<int>(request: new Box<int>());
                public static ValueTask<int> NamedExtension(ISender sender) => sender.SendValueTask<int>(request: new Ping());
                public static ValueTask<string> NamedStatic(ISender sender) => SenderExtensions.SendValueTask(sender: sender, request: new Box<string>());
                public static Task PublishNamed(IPublisher publisher) => publisher.Publish(notification: new Notice());
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("registry.AddRequest<global::Box<int>, int>();", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddRequest<global::Box<string>, string>();", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddRequest<global::Ping, int>();", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddNotification<global::Notice>();", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Inaccessible_handler_is_reported_and_skipped()
    {
        var result = Run(Composition + """
            public sealed class Ping : IRequest<int> { }
            public static class Container
            {
                private sealed class HiddenHandler : IRequestHandler<Ping, int>
                {
                    public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
                }
            }
            """);

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("SMG002", diagnostic.Id);
        Assert.DoesNotContain("HiddenHandler", result.Registrations, StringComparison.Ordinal);
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Open_generic_message_at_a_call_site_is_reported()
    {
        var result = Run(Composition + """
            public sealed class Box<T> : IRequest<T> { }
            public static class Usage
            {
                public static Task<T> Run<T>(ISender sender) => sender.Send(new Box<T>());
            }
            """);

        Assert.Contains("SMG003", result.Ids);
    }

    [Fact]
    public void Open_generic_handler_matching_nothing_is_reported_as_info()
    {
        var result = Run(Composition + """
            public sealed class Box<T> : IRequest<T> { }
            public sealed class BoxHandler<T> : IRequestHandler<Box<T>, T>
            {
                public Task<T> Handle(Box<T> request, CancellationToken cancellationToken) => Task.FromResult(default(T)!);
            }
            """);

        var diagnostic = Assert.Single(result.GeneratorDiagnostics);
        Assert.Equal("SMG004", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
    }

    [Fact]
    public void Non_literal_behavior_and_assembly_are_reported()
    {
        var result = Run("""
            public static class Composition
            {
                public static void Compose(IServiceCollection services, Type behavior, Assembly assembly)
                {
                    services.AddSimpleMediatorGenerated(o =>
                    {
                        o.AddBehavior(behavior);
                        o.RegisterAssembly(assembly);
                    });
                }
            }
            """);

        Assert.Equal(["SMG005", "SMG006"], result.Ids.OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void Diagnostics_are_only_reported_when_the_generated_entry_point_is_used()
    {
        var result = Run("""
            public sealed class Ping : IRequest<int> { }
            public static class Container
            {
                private sealed class HiddenHandler : IRequestHandler<Ping, int>
                {
                    public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
                }
            }
            """);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Constraints_are_honored_when_closing_open_generics()
    {
        var result = Run(Composition + """
            public interface ICommand { }
            public sealed class Launch : IRequest<string>, ICommand { }
            public sealed class Query : IRequest<int> { }
            public sealed class CommandBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>, ICommand
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            public sealed class ClassOnly<TRequest, TResponse> : IPreRequestHandler<TRequest, TResponse>
                where TRequest : IRequest<TResponse>
                where TResponse : class
            {
                public Task Handle(TRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("global::CommandBehavior<global::Launch, string>", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("global::CommandBehavior<global::Query", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("global::ClassOnly<global::Launch, string>", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("global::ClassOnly<global::Query", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Handlers_are_emitted_in_full_name_order()
    {
        var result = Run(Composition + """
            namespace B { public sealed class Handler : INotificationHandler<global::N> { public Task Handle(global::N n, CancellationToken c) => Task.CompletedTask; } }
            namespace A
            {
                public sealed class Outer
                {
                    public sealed class Handler : INotificationHandler<global::N> { public Task Handle(global::N n, CancellationToken c) => Task.CompletedTask; }
                }
            }
            public sealed class N : INotification { }
            """);

        var outer = result.Registrations.IndexOf("global::A.Outer.Handler>", StringComparison.Ordinal);
        var b = result.Registrations.IndexOf("global::B.Handler>", StringComparison.Ordinal);
        Assert.True(outer >= 0 && b > outer, result.Registrations);
    }

    [Fact]
    public void Referenced_assembly_in_RegisterAssembly_is_scanned()
    {
        // typeof(IMediator).Assembly is SimpleMediator itself: it declares no handlers, but must be
        // recorded as scanned so RegisterAssembly accepts it at runtime.
        var result = Run("""
            public static class Composition
            {
                public static void Compose(IServiceCollection services)
                    => services.AddSimpleMediatorGenerated(o => o.RegisterAssembly(typeof(IMediator).Assembly));
            }
            """);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("registry.AddAssembly(typeof(global::SimpleMediator.Interfaces.IMediator).Assembly);", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_generic_behavior_with_no_matching_message_is_known_and_does_not_throw_at_startup()
    {
        // A valid behavior whose constraints match no request/notification at compile time produces
        // zero closed registrations. It is still "known", so AddSimpleMediatorGenerated must not
        // throw when it is passed to AddBehavior: nothing is registered, and that's correct.
        var result = Run("""
            public interface ICommand { }
            public sealed class Query : IRequest<int> { }
            public sealed class CommandOnlyBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>, ICommand
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            public static class Composition
            {
                public static void Compose(IServiceCollection services)
                    => services.AddSimpleMediatorGenerated(o =>
                    {
                        o.RegisterAssembly(typeof(Composition).Assembly);
                        o.AddBehavior(typeof(CommandOnlyBehavior<,>));
                    });
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("registry.KnowBehavior(typeof(global::CommandOnlyBehavior<,>));", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("global::CommandOnlyBehavior<global::Query", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_behavior_type_still_throws_at_startup()
    {
        // A behavior passed only as an AddBehavior typeof(...) is recorded by the generator, but one
        // declared nowhere in the scanned compilation and never passed to AddBehavior is invisible.
        // At startup AddBehavior must still reject such a type as unknown rather than silently
        // skipping it (that path is covered end-to-end by the runtime validation).
        var result = Run("""
            public sealed class Query : IRequest<int> { }
            public sealed class NotABehavior { }
            public static class Composition
            {
                public static void Compose(IServiceCollection services)
                    => services.AddSimpleMediatorGenerated(o => o.RegisterAssembly(typeof(Composition).Assembly));
            }
            """);

        Assert.DoesNotContain("KnowBehavior(typeof(global::NotABehavior)", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void New_constraint_rejects_type_with_unset_required_members_CS9040()
    {
        // A class/struct with required members has a public parameterless constructor syntactically,
        // but CS9040 rejects it under new(): the chosen constructor does not set the required members.
        // The generator must not close a behavior over it, or the emitted code fails to compile.
        var result = Run(Composition + """
            public sealed class MustSet : IRequest<int> { public required string Name { get; init; } }
            public sealed class NeedsNew<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>, new()
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.DoesNotContain("global::NeedsNew<global::MustSet", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void New_constraint_accepts_type_with_SetsRequiredMembers_constructor()
    {
        var result = Run(Composition + """
            public sealed class Configured : IRequest<int>
            {
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public Configured() { }
                public required string Name { get; init; }
            }
            public sealed class NeedsNew<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>, new()
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) => next(cancellationToken);
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("global::NeedsNew<global::Configured, int>", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Generation_is_deterministic()
    {
        const string Source = Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class PingHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
            }
            """;

        Assert.Equal(Run(Source).Registrations, Run(Source).Registrations);
    }

    [Fact]
    public void Stream_requests_and_notification_behaviors_are_generated()
    {
        var result = Run("""
            public static class Composition
            {
                public static void Compose(IServiceCollection services)
                {
                    services.AddSimpleMediatorGenerated(o =>
                    {
                        o.RegisterAssembly(typeof(Composition).Assembly);
                        o.AddStreamBehavior(typeof(StreamLogBehavior<,>));
                        o.AddNotificationBehavior(typeof(NoticeLogBehavior<>));
                    });
                }
            }
            public sealed class NumberStream : IStreamRequest<int> { }
            public sealed class NumberStreamHandler : IStreamRequestHandler<NumberStream, int>
            {
                public async System.Collections.Generic.IAsyncEnumerable<int> Handle(NumberStream request, CancellationToken cancellationToken)
                {
                    await Task.Yield();
                    yield return 42;
                }
            }
            public sealed class StreamLogBehavior<TRequest, TResponse> : IStreamPipelineBehavior<TRequest, TResponse>
                where TRequest : IStreamRequest<TResponse>
            {
                public System.Collections.Generic.IAsyncEnumerable<TResponse> Handle(TRequest request, StreamHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
                    => next();
            }
            public sealed class Notice : INotification { }
            public sealed class NoticeLogBehavior<TNotification> : INotificationBehavior<TNotification>
                where TNotification : INotification
            {
                public Task Handle(TNotification notification, NotificationHandlerDelegate next, CancellationToken cancellationToken)
                    => next(cancellationToken);
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("registry.AddStreamRequest<global::NumberStream, int>();", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddHandler<global::SimpleMediator.Interfaces.IStreamRequestHandler<global::NumberStream, int>, global::NumberStreamHandler>", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddBehavior<global::SimpleMediator.Interfaces.IStreamPipelineBehavior<global::NumberStream, int>, global::StreamLogBehavior<global::NumberStream, int>>", result.Registrations, StringComparison.Ordinal);
        Assert.Contains("registry.AddBehavior<global::SimpleMediator.Interfaces.INotificationBehavior<global::Notice>, global::NoticeLogBehavior<global::Notice>>", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateSimpleMediatorModule_exports_public_module_populator_with_internal_handlers()
    {
        // Compile a referenced module assembly with [assembly: GenerateSimpleMediatorModule("Orders")]
        // and an INTERNAL handler, then reference it from a host compilation!
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var moduleSource = Usings + """
            [assembly: GenerateSimpleMediatorModule("Orders")]
            namespace OrdersModule
            {
                public sealed class CreateOrder : IRequest<int> { }
                internal sealed class CreateOrderHandler : IRequestHandler<CreateOrder, int>
                {
                    public Task<int> Handle(CreateOrder request, CancellationToken cancellationToken) => Task.FromResult(99);
                }
            }
            """;

        var moduleCompilation = CSharpCompilation.Create(
            "OrdersModuleAssembly",
            [CSharpSyntaxTree.ParseText(moduleSource, parseOptions)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver moduleDriver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        moduleDriver = moduleDriver.RunGeneratorsAndUpdateCompilation(moduleCompilation, out var updatedModuleCompilation, out var moduleDiagnostics);

        Assert.Empty(moduleDiagnostics);
        Assert.Empty(updatedModuleCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        using var peStream = new MemoryStream();
        var emitResult = updatedModuleCompilation.Emit(peStream);
        Assert.True(emitResult.Success);
        peStream.Position = 0;
        var moduleReference = MetadataReference.CreateFromStream(peStream);

        // Now compile the host project that references OrdersModuleAssembly and calls RegisterAssembly(typeof(CreateOrder).Assembly)
        var hostSource = Usings + """
            public static class HostComposition
            {
                public static void Compose(IServiceCollection services)
                {
                    services.AddSimpleMediatorGenerated(o => o.RegisterAssembly(typeof(OrdersModule.CreateOrder).Assembly));
                }
            }
            """;

        var hostCompilation = CSharpCompilation.Create(
            "HostAssembly",
            [CSharpSyntaxTree.ParseText(hostSource, parseOptions)],
            References.Value.Add(moduleReference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver hostDriver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        hostDriver = hostDriver.RunGeneratorsAndUpdateCompilation(hostCompilation, out var updatedHostCompilation, out var hostDiagnostics);

        Assert.Empty(hostDiagnostics);
        Assert.Empty(updatedHostCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var hostRegistrations = hostDriver.GetRunResult().Results
            .SelectMany(r => r.GeneratedSources)
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();

        Assert.Contains("global::SimpleMediator.SimpleMediatorGeneratedModule_Orders.Populate(registry);", hostRegistrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Incremental_pipeline_caches_output_when_unrelated_method_body_changes()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        const string InitialSource = Usings + Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class PingHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
            }
            """;

        var tree1 = CSharpSyntaxTree.ParseText(InitialSource, parseOptions);
        var compilation1 = CSharpCompilation.Create(
            "IncrementalInput",
            [tree1],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation1);

        var tree2 = CSharpSyntaxTree.ParseText(
            InitialSource.Replace("Task.FromResult(1)", "Task.FromResult(42)", StringComparison.Ordinal),
            parseOptions);
        var compilation2 = compilation1.ReplaceSyntaxTree(tree1, tree2);

        driver = driver.RunGenerators(compilation2);
        var runResult = driver.GetRunResult().Results.Single();

        Assert.All(
            runResult.TrackedSteps[SimpleMediatorGenerator.BuildModelStepName].SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));

        Assert.All(
            runResult.TrackedOutputSteps.SelectMany(step => step.Value).SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));

        var tree3 = CSharpSyntaxTree.ParseText(
            InitialSource + """
            public sealed class Pong : IRequest<string> { }
            public sealed class PongHandler : IRequestHandler<Pong, string>
            {
                public Task<string> Handle(Pong request, CancellationToken cancellationToken) => Task.FromResult("ok");
            }
            """,
            parseOptions);
        var compilation3 = compilation2.ReplaceSyntaxTree(tree2, tree3);

        driver = driver.RunGenerators(compilation3);
        var runResult3 = driver.GetRunResult().Results.Single();

        Assert.All(
            runResult3.TrackedSteps[SimpleMediatorGenerator.BuildModelStepName].SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Modified, output.Reason));

        var registrations3 = runResult3.GeneratedSources
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();
        Assert.Contains("registry.AddRequest<global::Pong, string>();", registrations3, StringComparison.Ordinal);
    }

    [Fact]
    public void Incremental_pipeline_recomputes_when_second_argument_type_changes_in_static_or_reordered_call()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        const string InitialSource = Usings + Composition + """
            public sealed class Box<T> : IRequest<int> { }
            public static class Usage
            {
                public static ValueTask<int> Call(ISender sender, CancellationToken ct)
                {
                    var req = new Box<int>();
                    _ = sender.Send(cancellationToken: ct, request: req);
                    return SenderExtensions.SendValueTask(sender, req);
                }
            }
            """;

        var tree1 = CSharpSyntaxTree.ParseText(InitialSource, parseOptions);
        var compilation1 = CSharpCompilation.Create(
            "IncrementalInput",
            [tree1],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation1);

        var tree2 = CSharpSyntaxTree.ParseText(
            InitialSource.Replace("new Box<int>()", "new Box<string>()", StringComparison.Ordinal),
            parseOptions);
        var compilation2 = compilation1.ReplaceSyntaxTree(tree1, tree2);

        driver = driver.RunGenerators(compilation2);
        var runResult2 = driver.GetRunResult().Results.Single();

        Assert.All(
            runResult2.TrackedSteps[SimpleMediatorGenerator.BuildModelStepName].SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Modified, output.Reason));

        var registrations2 = runResult2.GeneratedSources
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();
        Assert.Contains("registry.AddRequest<global::Box<string>, int>();", registrations2, StringComparison.Ordinal);
    }

    [Fact]
    public void Incremental_pipeline_recomputes_when_attribute_const_referenced_from_another_tree_changes()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        const string ModuleNamesSource = "public static class ModuleNames { public const string Name = \"Orders\"; }";
        const string MainSource = Usings + """
            [assembly: GenerateSimpleMediatorModule(ModuleNames.Name)]
            """ + Composition + """
            public sealed class Ping : IRequest<int> { }
            public sealed class PingHandler : IRequestHandler<Ping, int>
            {
                public Task<int> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(1);
            }
            """;

        var namesTree1 = CSharpSyntaxTree.ParseText(ModuleNamesSource, parseOptions, path: "ModuleNames.cs");
        var mainTree = CSharpSyntaxTree.ParseText(MainSource, parseOptions, path: "Main.cs");
        var compilation1 = CSharpCompilation.Create(
            "AttributeConstInput",
            [namesTree1, mainTree],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation1);
        var initialRegistrations = driver.GetRunResult().Results.Single().GeneratedSources
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();
        Assert.Contains("SimpleMediatorGeneratedModule_Orders.Populate(registry);", initialRegistrations, StringComparison.Ordinal);

        var namesTree2 = CSharpSyntaxTree.ParseText(
            ModuleNamesSource.Replace("Orders", "Billing", StringComparison.Ordinal),
            parseOptions,
            path: "ModuleNames.cs");
        var compilation2 = compilation1.ReplaceSyntaxTree(namesTree1, namesTree2);

        driver = driver.RunGenerators(compilation2);
        var runResult2 = driver.GetRunResult().Results.Single();

        Assert.All(
            runResult2.TrackedSteps[SimpleMediatorGenerator.BuildModelStepName].SelectMany(step => step.Outputs),
            output => Assert.Equal(IncrementalStepRunReason.Modified, output.Reason));

        var updatedRegistrations = runResult2.GeneratedSources
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();
        Assert.Contains("SimpleMediatorGeneratedModule_Billing.Populate(registry);", updatedRegistrations, StringComparison.Ordinal);
    }

    [Fact]
    public void Closed_handler_with_private_request_argument_reports_SMG002_and_compiles_without_CS0122()
    {
        const string Source = Composition + """
            public class Outer
            {
                private sealed class PrivateReq : IRequest<string> { }
                internal sealed class Handler : IRequestHandler<PrivateReq, string>
                {
                    Task<string> IRequestHandler<PrivateReq, string>.Handle(PrivateReq request, CancellationToken ct)
                        => Task.FromResult("ok");
                }
            }
            """;

        var result = Run(Source);

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "SMG002");
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Nested_request_in_generic_outer_with_private_type_argument_does_not_emit_CS0122()
    {
        const string Source = Composition + """
            public class Outer<T>
            {
                public sealed class Inner : IRequest<string> { }
            }

            public class Holder
            {
                private sealed class Secret { }
                internal sealed class Handler : IRequestHandler<Outer<Secret>.Inner, string>
                {
                    Task<string> IRequestHandler<Outer<Secret>.Inner, string>.Handle(Outer<Secret>.Inner request, CancellationToken ct)
                        => Task.FromResult("ok");
                }
            }
            """;

        var result = Run(Source);

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "SMG002");
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Multiple_closed_handlers_with_distinct_private_requests_each_report_SMG002_with_accurate_reason()
    {
        const string Source = Composition + """
            public class OuterA
            {
                private sealed class PrivateReqA : IRequest<string> { }
                internal sealed class HandlerA : IRequestHandler<PrivateReqA, string>
                {
                    Task<string> IRequestHandler<PrivateReqA, string>.Handle(PrivateReqA request, CancellationToken ct)
                        => Task.FromResult("a");
                }
            }

            public class OuterB
            {
                private sealed class PrivateReqB : IRequest<int> { }
                internal sealed class HandlerB : IRequestHandler<PrivateReqB, int>
                {
                    Task<int> IRequestHandler<PrivateReqB, int>.Handle(PrivateReqB request, CancellationToken ct)
                        => Task.FromResult(1);
                }
            }
            """;

        var result = Run(Source);
        var smg002 = result.GeneratorDiagnostics.Where(d => d.Id == "SMG002").ToArray();

        Assert.Equal(2, smg002.Length);
        Assert.All(smg002, d => Assert.Contains("private", d.GetMessage(), StringComparison.OrdinalIgnoreCase));
        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Open_generic_handler_with_hardcoded_private_response_does_not_emit_CS0122()
    {
        const string Source = Composition + """
            public class Outer
            {
                private sealed class Secret { }
                internal sealed class Req : IRequest<Secret> { }
                private sealed class OpenHandler<TReq> : IRequestHandler<TReq, Secret>
                    where TReq : IRequest<Secret>
                {
                    Task<Secret> IRequestHandler<TReq, Secret>.Handle(TReq request, CancellationToken ct)
                        => Task.FromResult(new Secret());
                }
            }
            """;

        var result = Run(Source);

        Assert.Empty(result.CompilationErrors);
    }

    [Fact]
    public void Open_generic_constraint_with_nested_type_in_generic_outer_does_not_throw()
    {
        const string Source = Composition + """
            public class Outer<T>
            {
                public class Inner { }
            }

            public sealed class MyReq : IRequest<Outer<MyReq>.Inner> { }

            public sealed class GenericHandler<TReq, TRes> : IRequestHandler<TReq, TRes>
                where TReq : IRequest<TRes>
                where TRes : Outer<TReq>.Inner, new()
            {
                public Task<TRes> Handle(TReq request, CancellationToken ct) => Task.FromResult(new TRes());
            }
            """;

        var result = Run(Source);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains(
            "GenericHandler<global::MyReq, global::Outer<global::MyReq>.Inner>",
            result.Registrations,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Incremental_edit_in_file_with_diagnostics_does_not_crash_with_CS8785()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        const string V1 = Usings + Composition + """
            public class Outer
            {
                private sealed class SecretReq : IRequest<int> { }
                private sealed class SecretHandler : IRequestHandler<SecretReq, int>
                {
                    public Task<int> Handle(SecretReq request, CancellationToken ct) => Task.FromResult(1);
                }
            }
            """;

        var tree1 = CSharpSyntaxTree.ParseText(V1, parseOptions, path: "Program.cs");
        var compilation1 = CSharpCompilation.Create(
            "IncrementalDiagInput",
            [tree1],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation1, out _, out var diags1);
        Assert.Contains(diags1, d => d.Id == "SMG002");

        var v2 = V1.Replace("=> Task.FromResult(1);", "{\nvar x = 1;\nreturn Task.FromResult(x);\n}", StringComparison.Ordinal);
        var tree2 = CSharpSyntaxTree.ParseText(v2, parseOptions, path: "Program.cs");
        var compilation2 = compilation1.ReplaceSyntaxTree(tree1, tree2);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation2, out var output2, out var diags2);
        Assert.DoesNotContain(diags2, d => d.Id == "CS8785");
        Assert.Contains(diags2, d => d.Id == "SMG002");
        Assert.Empty(output2.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Module_open_generic_handlers_close_over_host_requests_and_struct_handlers_are_registered()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var moduleSource = Usings + """
            [assembly: GenerateSimpleMediatorModule("Shared")]
            namespace SharedModule
            {
                public sealed class Echo<T> : IRequest<T>
                {
                    public Echo(T value) => Value = value;
                    public T Value { get; }
                }

                public sealed class EchoHandler<T> : IRequestHandler<Echo<T>, T>
                {
                    public Task<T> Handle(Echo<T> request, CancellationToken ct) => Task.FromResult(request.Value);
                }
            }
            """;

        var moduleCompilation = CSharpCompilation.Create(
            "SharedModuleAssembly",
            [CSharpSyntaxTree.ParseText(moduleSource, parseOptions)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver moduleDriver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        _ = moduleDriver.RunGeneratorsAndUpdateCompilation(moduleCompilation, out var updatedModule, out var moduleDiags);
        Assert.Empty(moduleDiags);

        using var peStream = new MemoryStream();
        Assert.True(updatedModule.Emit(peStream).Success);
        peStream.Position = 0;
        var moduleRef = MetadataReference.CreateFromStream(peStream);

        var hostSource = Usings + """
            namespace HostApp
            {
                public sealed class HostDto { }
                public sealed class StructPing : IRequest<int> { }
                public readonly struct StructPingHandler : IRequestHandler<StructPing, int>
                {
                    public StructPingHandler() { }
                    public Task<int> Handle(StructPing request, CancellationToken ct) => Task.FromResult(7);
                }

                public static class HostBoot
                {
                    public static async Task Run(IServiceCollection services, ISender sender)
                    {
                        services.AddSimpleMediatorGenerated(o =>
                        {
                            o.RegisterAssembly(typeof(HostBoot).Assembly);
                            o.RegisterAssembly(typeof(SharedModule.Echo<>).Assembly);
                        });
                        _ = await sender.Send(new SharedModule.Echo<HostDto>(new HostDto()));
                        _ = await sender.Send(new StructPing());
                    }
                }
            }
            """;

        var hostCompilation = CSharpCompilation.Create(
            "HostAppAssembly",
            [CSharpSyntaxTree.ParseText(hostSource, parseOptions)],
            References.Value.Add(moduleRef),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver hostDriver = CSharpGeneratorDriver.Create(
            [new SimpleMediatorGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        hostDriver = hostDriver.RunGeneratorsAndUpdateCompilation(hostCompilation, out var updatedHost, out var hostDiags);

        Assert.Empty(hostDiags);
        Assert.Empty(updatedHost.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var hostRegistrations = hostDriver.GetRunResult().Results
            .SelectMany(r => r.GeneratedSources)
            .First(g => g.HintName == SimpleMediatorGenerator.RegistrationsHintName)
            .SourceText.ToString();

        Assert.Contains("SharedModule.EchoHandler<global::HostApp.HostDto>", hostRegistrations, StringComparison.Ordinal);
        Assert.Contains("HostApp.StructPingHandler", hostRegistrations, StringComparison.Ordinal);
    }

    [Fact]
    public void New_constraint_excludes_arrays_interfaces_and_delegates()
    {
        var result = Run(Composition + """
            public enum Mode { A, B }
            public sealed class ArrayReq : IRequest<string[]> { }
            public sealed class InterfaceReq : IRequest<System.Collections.Generic.IReadOnlyList<int>> { }
            public sealed class DelegateReq : IRequest<Action> { }
            public sealed class EnumReq : IRequest<Mode> { }

            public sealed class NewResponseBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>
                where TResponse : new()
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
                    => next(cancellationToken);
            }

            public static class Wire
            {
                public static void Register(IServiceCollection services)
                    => services.AddSimpleMediatorGenerated(o =>
                    {
                        o.RegisterAssembly(typeof(Wire).Assembly);
                        o.AddBehavior(typeof(NewResponseBehavior<,>));
                    });
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("NewResponseBehavior<global::EnumReq, global::Mode>", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("NewResponseBehavior<global::ArrayReq", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("NewResponseBehavior<global::InterfaceReq", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("NewResponseBehavior<global::DelegateReq", result.Registrations, StringComparison.Ordinal);
    }

    [Fact]
    public void New_constraint_excludes_derived_class_with_inherited_required_member()
    {
        var result = Run(Composition + """
            public class BaseReq
            {
                public required string TenantId { get; init; }
            }

            public sealed class DerivedReq : BaseReq, IRequest<int> { }
            public sealed class PlainReq : IRequest<int> { }

            public sealed class NewRequestBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
                where TRequest : IRequest<TResponse>, new()
            {
                public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
                    => next(cancellationToken);
            }

            public static class Wire
            {
                public static void Register(IServiceCollection services)
                    => services.AddSimpleMediatorGenerated(o =>
                    {
                        o.RegisterAssembly(typeof(Wire).Assembly);
                        o.AddBehavior(typeof(NewRequestBehavior<,>));
                    });
            }
            """);

        Assert.Empty(result.CompilationErrors);
        Assert.Contains("NewRequestBehavior<global::PlainReq, int>", result.Registrations, StringComparison.Ordinal);
        Assert.DoesNotContain("NewRequestBehavior<global::DerivedReq", result.Registrations, StringComparison.Ordinal);
    }
}
