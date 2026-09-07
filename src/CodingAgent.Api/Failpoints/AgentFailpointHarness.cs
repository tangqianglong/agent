using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Api.Failpoints;

internal sealed partial class AgentFailpointHarness : IAgentFailpoint, IAgentFailpointController
{
    private const int MaximumConfiguredTriggerCount = 1_000_000;
    private readonly IReadOnlyDictionary<string, FailpointState> _states;
    private readonly ILogger _logger;

    public AgentFailpointHarness(AgentFailpointOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _states = CreateStates(options.Failpoints);
    }

    public async ValueTask HitAsync(string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name, nameof(name));
        cancellationToken.ThrowIfCancellationRequested();

        if (!_states.TryGetValue(name, out var state))
            return;

        var trigger = state.RecordHit();
        if (trigger is null)
            return;

        // The API accepts no payload, and this log records only the validated failpoint name and counters.
        _logger.LogWarning(
            "Agent failpoint {FailpointName} triggered at hit {HitNumber} as trigger {TriggerNumber} with behavior {Behavior}.",
            name,
            trigger.Value.HitNumber,
            trigger.Value.TriggerNumber,
            state.Behavior);

        if (state.Behavior == AgentFailpointBehavior.ThrowControlledException)
        {
            throw new AgentFailpointException(
                name,
                trigger.Value.HitNumber,
                trigger.Value.TriggerNumber);
        }

        await state.WaitUntilReleasedAsync(cancellationToken).ConfigureAwait(false);
    }

    public AgentFailpointSnapshot GetSnapshot(string name)
    {
        ValidateName(name, nameof(name));

        if (!_states.TryGetValue(name, out var state))
            throw new KeyNotFoundException($"Failpoint '{name}' is not configured.");

        return state.GetSnapshot(name);
    }

    public void Release(string name, int count = 1)
    {
        ValidateName(name, nameof(name));
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        if (!_states.TryGetValue(name, out var state))
            throw new KeyNotFoundException($"Failpoint '{name}' is not configured.");

        if (state.Behavior != AgentFailpointBehavior.WaitUntilReleased)
            throw new InvalidOperationException($"Failpoint '{name}' is not a wait failpoint.");

        state.Release(count);
    }

    private static IReadOnlyDictionary<string, FailpointState> CreateStates(
        IEnumerable<AgentFailpointDefinition>? definitions)
    {
        var states = new Dictionary<string, FailpointState>(StringComparer.Ordinal);

        foreach (var definition in definitions ?? [])
        {
            ArgumentNullException.ThrowIfNull(definition);
            ValidateName(definition.Name, $"{nameof(AgentFailpointOptions.Failpoints)}.{nameof(definition.Name)}");

            if (!Enum.IsDefined(definition.Behavior))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(definition.Behavior),
                    definition.Behavior,
                    "Unsupported failpoint behavior.");
            }

            ArgumentOutOfRangeException.ThrowIfLessThan(definition.TriggerOnHit, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(definition.MaxTriggerCount, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                definition.MaxTriggerCount,
                MaximumConfiguredTriggerCount);

            if (!states.TryAdd(
                    definition.Name,
                    new FailpointState(
                        definition.Behavior,
                        definition.TriggerOnHit,
                        definition.MaxTriggerCount)))
            {
                throw new ArgumentException(
                    $"Failpoint '{definition.Name}' is configured more than once.",
                    nameof(definitions));
            }
        }

        return states;
    }

    private static void ValidateName(string? name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name) || !SafeNameRegex().IsMatch(name))
        {
            throw new ArgumentException(
                "Failpoint names must contain 1-128 lowercase ASCII letters, digits, or underscores and start with a letter.",
                parameterName);
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeNameRegex();

    private sealed class FailpointState
    {
        private readonly object _sync = new();
        private readonly int _triggerOnHit;
        private readonly int _maxTriggerCount;
        private readonly object _waitSync = new();
        private readonly LinkedList<WaitRegistration> _waiters = [];
        private long _hitCount;
        private int _triggerCount;

        public FailpointState(
            AgentFailpointBehavior behavior,
            int triggerOnHit,
            int maxTriggerCount)
        {
            Behavior = behavior;
            _triggerOnHit = triggerOnHit;
            _maxTriggerCount = maxTriggerCount;
        }

        public AgentFailpointBehavior Behavior { get; }

        public TriggeredHit? RecordHit()
        {
            lock (_sync)
            {
                _hitCount++;

                if (_hitCount < _triggerOnHit || _triggerCount >= _maxTriggerCount)
                    return null;

                _triggerCount++;
                return new TriggeredHit(_hitCount, _triggerCount);
            }
        }

        public Task WaitUntilReleasedAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var waiter = new WaitRegistration();
            lock (_waitSync)
            {
                waiter.Node = _waiters.AddLast(waiter);
            }

            return AwaitReleaseAsync(waiter, cancellationToken);
        }

        public void Release(int count)
        {
            List<TaskCompletionSource> completions = new(count);
            lock (_waitSync)
            {
                if (_waiters.Count < count)
                {
                    throw new InvalidOperationException(
                        $"Cannot release {count} failpoint wait(s); only {_waiters.Count} wait(s) are active.");
                }

                for (var index = 0; index < count; index++)
                {
                    var node = _waiters.First!;
                    _waiters.RemoveFirst();
                    node.Value.Node = null;
                    completions.Add(node.Value.Completion);
                }
            }

            foreach (var completion in completions)
                completion.TrySetResult();
        }

        public AgentFailpointSnapshot GetSnapshot(string name)
        {
            lock (_sync)
            {
                return new AgentFailpointSnapshot(
                    name,
                    _hitCount,
                    _triggerCount,
                    GetWaitingCount(),
                    Behavior);
            }
        }

        private async Task AwaitReleaseAsync(
            WaitRegistration waiter,
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(
                static state =>
                {
                    var cancellation = (WaitCancellation)state!;
                    cancellation.Owner.CancelWaiter(cancellation.Waiter, cancellation.Token);
                },
                new WaitCancellation(this, waiter, cancellationToken));

            await waiter.Completion.Task.ConfigureAwait(false);
        }

        private void CancelWaiter(WaitRegistration waiter, CancellationToken cancellationToken)
        {
            var removed = false;
            lock (_waitSync)
            {
                if (waiter.Node?.List is not null)
                {
                    _waiters.Remove(waiter.Node);
                    waiter.Node = null;
                    removed = true;
                }
            }

            if (removed)
                waiter.Completion.TrySetCanceled(cancellationToken);
        }

        private int GetWaitingCount()
        {
            lock (_waitSync)
                return _waiters.Count;
        }

        private sealed class WaitRegistration
        {
            public TaskCompletionSource Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public LinkedListNode<WaitRegistration>? Node { get; set; }
        }

        private sealed record WaitCancellation(
            FailpointState Owner,
            WaitRegistration Waiter,
            CancellationToken Token);
    }

    private readonly record struct TriggeredHit(long HitNumber, int TriggerNumber);
}

