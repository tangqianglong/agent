# Docker daemon probe cancellation boundaries

Status: `productionAccepted=false`. This is a scoped local contract, not overall
repository or live production acceptance.

## Boundary contract

DockerDaemonProbe checks its caller token after a normal TLS-peer verification
completion, after synchronous invocation construction, inside the handled
invalid-configuration construction path, and after normal CLI completion before
classifying its result. A dependency may return normally even though its token was
cancelled. At these explicit boundaries, observed caller cancellation propagates
OperationCanceledException carrying that caller token instead of permitting the next
CLI invocation or returning a normal probe status, including Verified.

This applies to already-completed and genuinely suspended dependency tasks. Passing
a token down is not treated as proof that a normally completed dependency observed it.
Synchronous executable/TLS-material resolution is checked when invocation construction
returns; this does not interrupt the resolver mid-call or change its validation logic.

Existing entry cancellation, TLS/daemon identity checks, exact ordinal matching,
output/diagnostic bounds, non-cancelled status mappings, and independent dependency
faults are preserved. Foreign cancellation exceptions are not relabelled with the
caller token. The existing handled InvalidOperationException path still maps to
InvalidConfiguration unless caller cancellation is observed at that return boundary.

No shared-probe lifetime, cache, physical process ownership, deadline configuration,
public API, environment policy or Replay tuple changes. A shared admission probe
using CancellationToken.None continues to own its physical operation independently
of any one cancelled waiter. This patch does not detach unfinished work, kill a
noncooperative process immediately, cancel a resolver in progress, add an overall
probe deadline, or make cancellation and method return atomic. A cancellation
arriving after the final observation point can still race with return.

## Reproduction and regression scope

The frozen64 new cases ran against the byte-identical original production source,
without an extraction seam:40 passed and24 failed expected cancellation assertions.
Observed original behavior included two late TLS completions and two invocation
identity completions calling the injected CLI runner after caller cancellation, plus
two late command completions returning Verified after cancellation. These are actual
local injected-boundary observations, not live Docker process or unauthorized
production execution findings.

The same cases cover all peer and command statuses, inline/suspended completion,
non-cancelled controls, both synchronous identity providers and their handled failure
path, pre-cancelled entry, independent exception identity and foreign-token identity.
Unchanged runtime admission and Worker admission/health suites separately exercise
single-flight ownership, waiter cancellation, failure mapping and diagnostics. They
do not substitute for live Docker daemon, mTLS, deployment or whole-system acceptance.

## Primary references

Microsoft's managed-thread cancellation documentation describes cooperative
cancellation and polling by listeners. Docker CLI's first-party info implementation
passes the command context into its info operation. Neither makes an enclosing C#
probe's post-dependency decision atomic or automatically cancellation-aware.
Certificate-verified bounded HTTPS hashes and phrase checks are recorded in the
classified round evidence; reference bodies were not retained.
