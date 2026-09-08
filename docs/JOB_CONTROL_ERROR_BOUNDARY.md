# Job-control HTTP error boundary

Approve, reject and retry requests pass through the existing HTTP authentication,
scopes, idempotency parsing and actual job manager. Durable state reads can throw
unclassified InvalidOperationException values before a mutation is attempted.
The controller previously copied any such exception Message into ProblemDetails.
Backend diagnostics are not a public response contract and may contain sensitive
provider configuration, private paths or arbitrarily long text.

## Contract

- Only the broad InvalidOperationException catches in the three job-control
  actions now use one fixed public detail. Exceptions are not string-filtered or
  classified by message. Message, inner exceptions and Data are never copied
  into these responses.
- The existing HTTP409 status and action-specific title are unchanged. This is
  not a new backend-failure status classification or a claim that every backend
  failure is a business conflict. A later status migration needs separate review.
- Existing ProblemDetails correlation and security headers remain authoritative.
  The detail asks the caller to check current job state before another action;
  it does not assert a rollback or a safe automatic retry.
- Explicit typed idempotency, availability, queue and policy responses retain
  their current public contracts. No exception logging, telemetry dimensions,
  source identity, job ownership, durable transaction, approval execution,
  retry admission or idempotency algorithm is changed.
- Stored job/event/result error text and server-side diagnostics are outside
  this scope. This change is not a repository-wide information-flow audit.

## Executable evidence

36 additive TestServer HTTP cases use the actual API pipeline, controller and
job manager, replacing only the durable storage boundary. Twelve cases vary
approve/reject/retry, synchronous/asynchronously completed storage faults and
absent/present valid idempotency headers. They inject only synthetic provider
text with a32KiB password canary, private-path marker and nested diagnostics.
Before the production change, all12returned the injected provider detail;
all24explicit authentication/scope/key/not-found/typed-error controls passed.
The12cases also verify unchanged409/title/correlation, exactly one durable read,
zero attempted writes, no false replay header, a fixed detail and sub1KiB body.

The initial new fixture had a missing model namespace and nullable extension
access, corrected before the first behavioral run; a duplicate-scope setup was
also removed before execution. Both compiler failures are retained. The final
fixture is frozen before executable red and is not altered for implementation.
No production SQL, external identity provider, user data or credentials are used.
TestServer does not establish production Kestrel/TLS/SQL or hosted acceptance.

This boundary follows the ASP.NET Core production error-handling principle of
not serving sensitive exception details. The official Microsoft error-handling
page was retrieved with default HTTPS certificate verification; actual local
code and executable tests, not a documentation assertion, establish this defect.

Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
