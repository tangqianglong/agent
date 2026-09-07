using CodingAgent.Domain.Models;

namespace CodingAgent.EventRetention;

internal static class EventRetentionPlanner
{
    public const string SchemaVersionV1 = "coding-agent-event-retention-plan/v1";
    public const string SchemaVersionV2 = "coding-agent-event-retention-plan/v2";

    public static async Task<EventRetentionReport> RunAsync(
        IEventRetentionSource source,
        EventRetentionOptions options,
        byte[]? membershipBindingKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);

        await source.InitializeAsync(cancellationToken);
        var before = await source.DiscoverAsync(options.CutoffUtc, options.SampleJobs, cancellationToken);

        var sampledJobs = 0;
        long expectedEvents = 0;
        long eventsRead = 0;
        long pageReads = 0;
        var missingSampleJobs = 0;
        var nonTerminalSamples = 0;
        var ineligibleSamples = 0;
        var sampleMetadataMismatches = 0;
        long missingSequences = 0;
        long duplicateOrOutOfOrderEvents = 0;
        long eventJobIdMismatches = 0;
        long timestampRegressions = 0;
        long eventCountMismatches = 0;
        long lastSequenceMismatches = 0;
        long oversizedPages = 0;
        long nonAdvancingPages = 0;
        var truncatedSamples = 0;

        foreach (var candidate in before.SampleCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sampledJobs++;
            expectedEvents += candidate.EventCount;
            var observation = await source.LoadJobAsync(candidate.JobId, cancellationToken);
            if (observation is null)
            {
                missingSampleJobs++;
                continue;
            }

            if (!IsTerminal(observation.Status))
                nonTerminalSamples++;
            if (observation.EligibilityTimestamp is not { } eligibilityTimestamp ||
                eligibilityTimestamp >= options.CutoffUtc)
            {
                ineligibleSamples++;
            }
            if (observation.Status != candidate.Status ||
                observation.EligibilityTimestamp != candidate.EligibilityTimestamp ||
                observation.LastEventSequence != candidate.LastEventSequence ||
                !string.Equals(observation.JobPayloadDigest, candidate.JobPayloadDigest, StringComparison.Ordinal))
            {
                sampleMetadataMismatches++;
            }

            long cursor = 0;
            long observedEvents = 0;
            long expectedSequence = 1;
            DateTimeOffset? previousTimestamp = null;
            var truncated = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (observedEvents >= options.MaxEventsPerSample)
                {
                    var probe = await source.LoadEventPageAsync(
                        candidate.JobId,
                        cursor,
                        1,
                        cancellationToken);
                    pageReads++;
                    if (probe.Count > 0)
                    {
                        truncatedSamples++;
                        truncated = true;
                    }
                    break;
                }

                var remaining = options.MaxEventsPerSample - observedEvents;
                var requested = (int)Math.Min(options.PageSize, remaining);
                var page = await source.LoadEventPageAsync(
                    candidate.JobId,
                    cursor,
                    requested,
                    cancellationToken);
                pageReads++;
                if (page.Count > requested)
                    oversizedPages++;
                if (page.Count == 0) break;

                var maximumSequence = cursor;
                foreach (var jobEvent in page)
                {
                    observedEvents++;
                    eventsRead++;
                    if (jobEvent.Sequence < expectedSequence)
                    {
                        duplicateOrOutOfOrderEvents++;
                    }
                    else
                    {
                        if (jobEvent.Sequence > expectedSequence)
                            missingSequences += jobEvent.Sequence - expectedSequence;
                        expectedSequence = jobEvent.Sequence + 1;
                    }

                    if (jobEvent.JobId != candidate.JobId)
                        eventJobIdMismatches++;
                    if (previousTimestamp.HasValue && jobEvent.Progress.Timestamp < previousTimestamp.Value)
                        timestampRegressions++;
                    previousTimestamp = jobEvent.Progress.Timestamp;
                    maximumSequence = Math.Max(maximumSequence, jobEvent.Sequence);
                }

                if (maximumSequence <= cursor)
                {
                    nonAdvancingPages++;
                    break;
                }
                cursor = maximumSequence;
            }

            if (!truncated && observedEvents != candidate.EventCount)
                eventCountMismatches++;
            if (!truncated && (cursor != candidate.MaximumSequence || cursor != candidate.LastEventSequence))
                lastSequenceMismatches++;
        }

        var after = await source.DiscoverAsync(options.CutoffUtc, options.SampleJobs, cancellationToken);
        var sourceChanged = !string.Equals(before.Fingerprint, after.Fingerprint, StringComparison.Ordinal) ||
                            before.Dataset != after.Dataset ||
                            before.Candidates != after.Candidates;
        var insufficientSample = before.Candidates.EligibleJobs == 0 || sampledJobs == 0 || eventsRead == 0;
        var issues = before.Issues;
        var isClean = issues.DuplicateJobIds == 0 &&
                      issues.MalformedJobs == 0 &&
                      issues.SequenceSummaryMismatches == 0 &&
                      issues.LastSequenceMismatches == 0 &&
                      issues.EventJobIdMismatches == 0 &&
                      missingSampleJobs == 0 &&
                      nonTerminalSamples == 0 &&
                      ineligibleSamples == 0 &&
                      sampleMetadataMismatches == 0 &&
                      missingSequences == 0 &&
                      duplicateOrOutOfOrderEvents == 0 &&
                      eventJobIdMismatches == 0 &&
                      timestampRegressions == 0 &&
                      eventCountMismatches == 0 &&
                      lastSequenceMismatches == 0 &&
                      oversizedPages == 0 &&
                      nonAdvancingPages == 0 &&
                      truncatedSamples == 0 &&
                      !sourceChanged &&
                      !insufficientSample;

        EventRetentionMembershipBinding? membershipBinding = null;
        if (membershipBindingKey is not null)
        {
            membershipBinding = new EventRetentionMembershipBinding(
                EventRetentionMembership.Scheme,
                EventRetentionMembership.ComputeKeyId(membershipBindingKey),
                EventRetentionMembership.ComputeCommitment(
                    membershipBindingKey,
                    source.ProviderName,
                    options.CutoffUtc,
                    before.MembershipCandidates),
                before.MembershipCandidates.Count);
        }
        var limitations = source.Limitations.Concat(membershipBinding is null
            ? ["The v1 plan contains aggregate-only evidence and does not bind candidate identifiers."]
            :
            [
                "The v2 candidate-set HMAC binds Job identifiers and eligibility/Event sequence aggregates, but not Job or Event payload bytes.",
                "Membership binding key custody, rotation, and KMS/HSM enforcement remain deployment responsibilities."
            ]).ToArray();

        return new EventRetentionReport(
            membershipBinding is null ? SchemaVersionV1 : SchemaVersionV2,
            DateTimeOffset.UtcNow,
            source.ProviderName,
            ReadOnly: true,
            DestructiveActionsEnabled: false,
            new EventRetentionPolicy(
                options.CutoffUtc,
                options.MinimumTerminalAgeHours,
                source.EligibilityTimestampSource,
                [AgentJobStatus.Succeeded, AgentJobStatus.Failed, AgentJobStatus.Cancelled],
                options.SampleJobs,
                options.PageSize,
                options.MaxEventsPerSample),
            before.Dataset,
            before.Candidates,
            new EventRetentionValidationSummary(sampledJobs, expectedEvents, eventsRead, pageReads),
            new EventRetentionIntegritySummary(
                issues.DuplicateJobIds,
                issues.MalformedJobs,
                issues.SequenceSummaryMismatches,
                issues.LastSequenceMismatches,
                issues.EventJobIdMismatches,
                missingSampleJobs,
                nonTerminalSamples,
                ineligibleSamples,
                sampleMetadataMismatches,
                missingSequences,
                duplicateOrOutOfOrderEvents,
                eventJobIdMismatches,
                timestampRegressions,
                eventCountMismatches,
                lastSequenceMismatches,
                oversizedPages,
                nonAdvancingPages,
                truncatedSamples,
                sourceChanged,
                insufficientSample,
                isClean),
            limitations,
            membershipBinding);
    }

    private static bool IsTerminal(AgentJobStatus status) =>
        status is AgentJobStatus.Succeeded or AgentJobStatus.Failed or AgentJobStatus.Cancelled;
}
