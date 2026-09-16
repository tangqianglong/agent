using CodingAgent.Domain.Models;

namespace CodingAgent.Application.Orchestration;

/// <summary>
/// Per-normalization lazy target lookup. Each visited candidate target occurrence is
/// normalized at most once; unvisited suffixes retain the existing early-match behavior.
/// Not an atomic snapshot against concurrent producer mutation or a bound on all plan work.
/// </summary>
internal sealed class OrchestrationPlanTargetLookup
{
    private readonly Func<string, string> _normalize;
    private readonly Dictionary<TaskStep, CandidateTargets> _candidates = new(ReferenceEqualityComparer.Instance);

    public OrchestrationPlanTargetLookup(Func<string, string> normalize) => _normalize = normalize;

    public bool Overlaps(TaskStep candidate, HashSet<string> architectTargets)
    {
        if (!_candidates.TryGetValue(candidate, out var targets))
        {
            targets = new CandidateTargets(candidate.TargetFiles);
            _candidates.Add(candidate, targets);
        }
        return targets.Overlaps(architectTargets, _normalize);
    }

    private sealed class CandidateTargets(List<string> source)
    {
        private readonly HashSet<string> _prefix = new(StringComparer.OrdinalIgnoreCase);
        private int _nextTarget;

        public bool Overlaps(HashSet<string> architectTargets, Func<string, string> normalize)
        {
            // Probe the architect's targets against the cached prefix, rather than replaying
            // every candidate path for every architect that has this direct dependent.
            if (_prefix.Overlaps(architectTargets)) return true;
            while (_nextTarget < source.Count)
            {
                var target = normalize(source[_nextTarget]);
                _prefix.Add(target);
                _nextTarget++;
                if (architectTargets.Contains(target)) return true;
            }
            return false;
        }
    }
}
