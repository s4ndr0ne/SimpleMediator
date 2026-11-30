using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SimpleMediator.Outbox;

/// <summary>Registers the provider-agnostic SimpleMediator outbox publisher and hosted dispatcher.</summary>
public static class OutboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers outbox services. The application must register <see cref="IOutboxStore"/> and
    /// <see cref="IOutboxSerializer"/> implementations, and must call <c>AddSimpleMediator</c> separately.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional dispatcher configuration. May be supplied by repeated calls; each delegate runs in registration order.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddSimpleMediatorOutbox(
        this IServiceCollection services,
        Action<OutboxOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var builder = services.AddOptions<OutboxOptions>();
        if (configure is not null)
        {
            builder.Configure(configure);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>>(OutboxOptionsValidator.Instance));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IOutboxSignal, OutboxSignal>();
        services.TryAddSingleton(static provider =>
            provider.GetRequiredService<IOptions<OutboxOptions>>().Value);
        services.TryAddScoped<IOutboxPublisher, OutboxPublisher>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxDispatcherService>());
        return services;
    }

    private sealed class OutboxOptionsValidator : IValidateOptions<OutboxOptions>
    {
        public static readonly OutboxOptionsValidator Instance = new();
        private static readonly TimeSpan MaxTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromDays(3650);

        public ValidateOptionsResult Validate(string? name, OutboxOptions options)
        {
            List<string>? failures = null;

            if (options.BatchSize <= 0)
            {
                failures = ["BatchSize must be greater than zero."];
            }

            if (options.PollingInterval <= TimeSpan.Zero || options.PollingInterval > MaxTimerDuration)
            {
                (failures ??= []).Add("PollingInterval must be greater than zero and not exceed the maximum timer duration.");
            }

            if (options.LeaseDuration <= TimeSpan.Zero)
            {
                (failures ??= []).Add("LeaseDuration must be greater than zero.");
            }

            if (options.LeaseRenewalInterval <= TimeSpan.Zero
                || options.LeaseRenewalInterval >= options.LeaseDuration
                || options.LeaseRenewalInterval > MaxTimerDuration)
            {
                (failures ??= []).Add("LeaseRenewalInterval must be greater than zero, less than LeaseDuration, and not exceed the maximum timer duration.");
            }

            if (options.RetryDelay < TimeSpan.Zero || options.RetryDelay > MaxRetryDelay)
            {
                (failures ??= []).Add("RetryDelay cannot be negative or exceed 10 years.");
            }

            if (options.MaxDegreeOfParallelism <= 0)
            {
                (failures ??= []).Add("MaxDegreeOfParallelism must be greater than zero.");
            }

            return failures is null
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(failures);
        }
    }
}
