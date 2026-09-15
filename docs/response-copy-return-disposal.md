# Response copy settlement after pooled buffer return

The OpenAI-compatible response serialization path must not report successful
completion after it observes disposal during copy-buffer cleanup. Reaching EOF
only settles input reading: full-rental zeroing and `ArrayPool.Return` still belong
to the active copy lifetime. A concurrent content or response `Dispose` can finish
while that cleanup is outstanding.

After successful buffer return, the serializer retains its existing cancellation
checkpoint and then rechecks disposal intent before reporting success. Disposal
rejection uses the existing terminal failure/cleanup path; no new lock, task,
public API, option, or injection seam is introduced. A physical copy/return
exception still wins over later cancellation/disposal. Cancellation at this final
checkpoint retains its original token and precedence over disposal.

Byte ownership is unchanged: a failed copy cannot release its response-budget
reservation until its copy cleanup AND the owning explicit disposal, if any, have
settled. Repeated disposal does not settle another call's cleanup. Full-rental
zeroing, single-active-copy admission, and success retaining its reservation until
response disposal are unchanged.

Tests use the actual content and budget with the existing internal pool argument.
They hold return deterministically after empty, small, and exact-limit payloads,
exercise direct/content-owning response disposal, cleanup faults, cancellation,
return faults, and independently pending owning disposal. All gates are bounded,
unblocked, and physical tasks/waiters observed during fixture cleanup, including
on the pristine failing baseline. Destination bytes may already have been written;
rejecting success does not roll back or erase caller-owned destinations.

This is a checkpoint guarantee for serialization, not atomic synchronization of
all `HttpContent` behavior. Disposal after the final checkpoint can race with task
completion. Nonvirtual cached copies and work done by base buffering after
serialization are outside scope. It does not prove forced interruption, eventual
recovery from nonreturning external operations, SDK/caller heap-copy accounting,
or live provider acceptance. The response lease remains held for unsettled work.

The pinned design reference is dotnet/runtime v10.0.0 `HttpContent.cs`, not a claim
about the latest or every deployed runtime. Its public copy precheck rejects an
already-disposed content with a direct `ObjectDisposedException`; an exception
raised within active serialization is wrapped in `HttpRequestException`. These
are separate test oracles. The initial incorrect retry oracle and revised pristine
RED are retained in the round evidence rather than counted as production failures.

Replay tuple unchanged. Scoped verification: repository/local contract passed;
live production acceptance pending. Overall: repository/local contract NOT passed;
live production acceptance pending.
