# Repository status and version storage

Updated: 2026-09-09 UTC (round552 final comparison observed 2026-09-09T15:57:58.478280+00:00).

## Version storage policy

- Source version history belongs in `https://github.com/tangqianglong/agent.git`.
- The requested end state is no local source copies. It is NOT achieved: one
  active checkout and Git metadata currently remain. This is an explicitly
  incomplete migration, not permission to keep local versions indefinitely.
  On 2026-09-09 the user explicitly authorized temporary editing/testing in the
  existing checkout and GitHub synchronization. This does not authorize additional
  source copies or indefinite retention. Do not retry the policy-denied Git-metadata
  deletion. Do not create per-round source snapshots, duplicate version directories,
  source ZIPs, or binary backups. Do not delete unproven user-owned files.
- Keep generated build output, caches, test evidence, and ordinary work notes
  classified in the existing generated-output archive, not in source commits.
  Reuse build output. Existing local archives and user files are not deleted
  by this change; any cleanup must first establish ownership and safety.
- Do not commit environment secrets, private keys, local credentials, or runtime
  data. Ignore rules are defense in depth, not a substitute for reviewing the
  exact staged files before every push.
- Push explicit branches after checking the remote state and validation results.
  Never force-push, create release tags, publish images, or deploy merely to
  store a source version. Production signing and release approval are separate.

## Initial source import

The initial import contains the round466 source state, plus this status, a README
notice, and repository ignore rules. Existing production source, tests, workflows,
23 dependency lockfiles, and Replay identities are unchanged from round466.
At initial import, the unfinished round467 `DotnetTestDiscoveryAdmissionTests.cs` was not part of
that imported revision: it had compiled locally but had not been executed and
its production fix was not implemented. The round467 results below supersede
that historical unfinished-work notice, not the recorded import evidence.

The initial import commit uses `[skip ci]` only for this archival transfer. The
existing default-branch workflow can automatically attest artifacts after its
validation job; source storage does not authorize that signing operation. No
workflow/Gate is disabled or altered. This import therefore supplies no new
GitHub Actions acceptance evidence. Subsequent development validation must run
without a skip directive, normally on a non-default work branch; default-branch
attestation/release requires a separately reviewed approval configuration.

## Latest local verification: round552 - operator TLS leased callback authority

- Baseline50a164fde6c39f9700ac8fc470acb1741cd0f323 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. A retained lease previously called
  material validation directly even after generation retirement/provider disposal
  or expiry of the UTC/monotonic stale budget while background polling was delayed.
  Keeping certificates alive and initiating connection Abort are not authentication
  authority. Require a live owned lease on the current non-retired generation,
  non-disposed provider and the existing acceptance window before native validation
  and again before accepting its successful result.
- Native chain work remains outside the provider state lock. Each admitted validation
  holds private per-generation custody until its finally block settles; every retired
  disposal path now waits for both connection leases and active validations. Multiple
  validations cannot share one release. These private counts grant no authority and
  do not change the existing connection lease metric. Trust roots, chain/EKU/key-usage/
  strength policy, reason precedence, deadlines, reload diagnostics and Abort behavior
  are unchanged. No new native-validation timeout or physical Abort guarantee is added.
- New30 authority cases were frozen before implementation: compiled baseline10 Passed/
  20 Failed. New6 custody cases were separately frozen: baseline3 Passed/3 Failed.
  Final36 passed; both files and all existing tests/assertions/deadlines remain byte-
  unchanged. Real generated X509 certificates exercise the actual leased callback.
  Clock barriers pause at the successful completion boundary; recording Abort contexts
  and managed callbacks are not live handshake, revocation or exploitability evidence.
- Five compiled runtime mutants were caught with11/5/6/4/2 failures: removed completion
  check, retired/disposed authority, missing deadline check, early certificate disposal
  and coalesced custody release. Preflight retained a71-case Gate run with70 pass/1 fail:
  extraction had removed the existing test_stale_not_relaxed mutation target. Restore
  the semantically equivalent single-read expiry local, not the test. Exact inverse
  replacement reproduces the prior provider hash. Rerun all71 Gate tests and all five
  compiled mutants on corrected source; final71 pass, mutants again11/5/6/4/2 failures,
  restored36 pass. All initial receipts are retained; no source/binary backups.
- Final35-command matrix on one source inventory has34 successes and1 failure, NOT
  35/35: selected .NET9704 =9152 Passed/532 NotExecuted/20 Failed. Exact raw test-name,
  outcome, error-message and stack rows equal the union of prior9456 and expanded248
  TLS/wire rows. Original HEAD's212 existing TLS rows (192 Passed/20 Failed) are
  unchanged, plus36 new Passed. All20 mandatory Windows OTLP failures remain visible:
  16 ActualTls12ClientCertificateMessageContainsEverySuppliedIssuer cases and4
  ActualFactoryAuthenticatesToIndependentRootsOnlyPeer cases. This change neither
  causes nor repairs those reproduced baseline results; do not suppress them or
  call the selected solution test command successful.
- Operator-focused144 passed. Each fixed SQL repeat has161 =157 Passed/4 NotExecuted.
  Workflow375 =371 passed/4 skipped; operator TLS Gate tests71 passed. Locked restore,
  Release build, format, direct/transitive NuGet audit, relevant policy Gates and
  actionlint/zizmor passed. NuGet23 projects report zero vulnerable rows; all23 locks
  unchanged. Skips and unchanged failures are not acceptance evidence.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Classified evidence: gate-and-test-evidence/round552-operator-tls-validation-authority-20260909.
  FINAL-RESULT-COMPARISON-UNSEALED.json qualifies the final corrected source. Microsoft
  callback documentation and dotnet/aspnetcore Kestrel source were fetched read-only
  with HTTP200 and retained hashes; they provide API/design context, not live acceptance.
- Historical round543 one-second release-phase timeout is NOT causally repaired.
  No new hosted CI conclusion or live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
  acceptance. Existing temporary checkout and Git metadata remain; no-local-source
  migration is incomplete. No main update, signing, release, image publication,
  deployment, installs, additional source copies, deletions or CRM changes.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round551 - conservative SQL mixed-error retry admission

- Baseline5824fb84dc700663d0df714c5f94ee224f755eea on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. The default SQL deadlock detector
  previously admitted a whole SqlException using only its first Number1205, silently
  ignoring later timeout, connection, constraint or other errors. Keep leading1205
  mandatory and inspect every error: only1205 and3621 (statement terminated) are
  admitted. No broader transient list, nonleading1205, message or nested search.
- A callsite audit found the same first-error-only gap inside the existing immediate
  command-approval-expiry and retained-Git-reference unavailable wrappers. Both now
  reuse the shared classifier while keeping their exact immediate domain shapes.
  No new wrapper/raw/aggregate authority is added. Retry loops, total deadlines,
  caller cancellation, physical cleanup custody, CAS/immutable registration rules,
  attempts, delays, exception preservation and metric identities remain unchanged.
  Rejected mixed bundles are not counted as retried/exhausted deadlocks. Availability
  may decrease for ambiguous bundles; authoritative reconciliation takes priority.
- 100 new tests in two files were frozen before their respective production changes;
  both files stayed byte-identical after freezing. The default baseline compiled with
  24 Passed/34 Failed; the wrapper baseline compiled with30 Passed/12 Failed. Final
  new100 passed. Default focused86 passed, wrapper plus existing recovery156 passed,
  and restored combined deadlock128 passed. All original test bytes/assertions/
  deadlines remain unchanged. Five compilable runtime mutants were caught with
  8/40/10/6/6 failures (truncated scan, any1205 widening,3621 rejection and each caller
  bypass). Source restored in memory; no source snapshots or binary backups.
- An intermediate default-only31/31 matrix passed and is retained. Its9414 raw
  name/outcome/error rows remain unchanged in the expanded final32/32 matrix on one
  source inventory. Final selected .NET9456 =8924 Passed/532 NotExecuted; all9356
  pre-round raw rows unchanged plus100 Passed. Two fixed SQL repeats each have
  161 =157 Passed/4 NotExecuted. Workflow375 =371 passed/4 skipped; deadlock-policy
  Gate tests9/9. Locked restore, Release build, format, direct/transitive NuGet audit,
  relevant Gates and workflow lints passed. NuGet23 projects report zero vulnerable
  rows and23 dependency locks are unchanged. No skipped test is acceptance evidence.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Classified evidence: gate-and-test-evidence/round551-sql-mixed-error-retry-admission-20260909.
  EXPANDED-FINAL-RESULT-COMPARISON-UNSEALED.json is authoritative for final source;
  FINAL-RESULT-COMPARISON-UNSEALED.json describes only the retained intermediate state.
  Microsoft first-error/1205/3621 references and EF Core's broader classifier were
  fetched read-only with HTTP200/hash receipts; the EF Core policy was not imported.
  Managed SqlException bundles are synthetic, not evidence a live server emitted
  them or proof of rollback. Pre-existing recovery fixtures use local fault peers.
- Historical round543 one-second release timeout is NOT causally repaired; original
  scheduling traces remain unavailable. No new hosted CI conclusion, SQL rollback
  receipt, or GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance is claimed.
  No-local-source migration remains incomplete: the authorized temporary checkout
  and Git metadata remain. No new checkout, source/binary backup, installation,
  deletion, CRM change, main update, signing, release, deployment or manual hosted run.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round550 - terminal SQL abort telemetry

- Baseline 3de51be6b0cee9020c5d36be331f0d2d50b8b325 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. Review rejected the proposed inline
  Abort driver-blocking hypothesis: the concrete SQL session already queues
  Close/finally-Dispose with Task.Run and contracts Abort as nonblocking initiation.
  A deliberately blocking fake Abort would not establish a concrete production bug.
- Actual background terminal aborts previously had no pending/completion metrics.
  Add independent primitive-only accounting: pending includes queued/running work
  until the entire Close/finally-Dispose settles, and cumulative completed/failed
  outcomes are fixed and payload-free. Recording does not initialize AgentDiagnostics
  or invoke even cold instrument-publication or measurement observers. Export uses
  one zero-tag ObservableGauge<long> and two fixed-outcome ObservableCounter<long>
  series. Completed means local provider calls returned, NOT confirmed SQL release.
  Close/finally-Dispose ordering, original exception precedence, concrete Abort
  idempotence, background fault observation, original Task.Run scheduling and all
  deadlines remain unchanged. No bounded-queue or ThreadPool-starvation fix claimed.
- Fourteen new tests were frozen before production edits. Original production failed
  all14 because the diagnostics/helper did not exist; implementation passed14/14.
  Coverage includes real unopened SqlConnection Abort wiring/idempotence (no live
  SQL server), blocked Close and Dispose, pending retention while another operation
  settles, late faults, throw combinations, hostile cold publication in child processes,
  hostile warm collection and actual OpenTelemetry typed cumulative/gauge export.
  Existing test source only gains a three-line route for the new test-only child probe;
  all other existing test bytes, assertions and deadlines remain identical.
- Four compilable mutants were rejected: premature accounting settlement (4/4 failed),
  inverted outcome (4/4), cold Meter initialization on recording (2/2), and missing
  concrete SQL wrapper wiring (1/1). Source restored in memory; no source snapshots
  or binary backups. The first29-command matrix had28 pass and one whitespace-only
  format failure; all9356 selected .NET tests had passing/nonexecuted outcomes.
  The only correction expands one new ProcessStartInfo initializer across lines;
  exact reverse replacement reproduces the initial frozen test hash. No assertion or
  runtime semantics changed. Both freezes and the failed formatter receipt are retained.
- A distinct final formatted29/29 matrix passed on one unchanged source inventory:
  locked restore, Release build, format, selected solution tests, direct/transitive
  NuGet audit, workflow contracts, relevant Gates, actionlint/zizmor and two fixed SQL
  repeats. .NET9356 =8824 Passed/532 NotExecuted; all9342 prior raw name/outcome/error
  rows unchanged plus14 Passed. Each fixed SQL repeat has161 =157 Passed/4 NotExecuted.
  Workflow375 =371 passed/4 skipped. NuGet23 projects report zero vulnerable rows;
  all23 dependency locks unchanged. No failures/skips are reclassified as acceptance.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Classified evidence: gate-and-test-evidence/round550-sql-terminal-abort-telemetry-20260909.
  FORMATTED-FINAL-RESULT-COMPARISON-UNSEALED.json is authoritative final qualification;
  first-matrix receipts remain historical. Microsoft metrics-instrumentation guidance
  was fetched read-only with HTTP200 and a retained content hash after an empty
  web-tool result; it is API guidance, not historical failure-cause evidence.
- Historical round543 one-second release-phase timeout is NOT causally repaired;
  original scheduling traces are unavailable. No new hosted CI conclusion, live SQL
  release proof or SQL/GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance is claimed.
  Monitoring backend collection/alert behavior still requires live acceptance. Existing
  temporary checkout and Git metadata remain, so no-local-source migration is incomplete.
  No main update, signing, release, image publication, deployment, installs or CRM changes.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round549 - SQL cleanup timeout diagnostics

- Baseline bb9ae6a44d2b5b185e3dbf879fce3accfabe59a5 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. Timeout classification previously
  exposed phase and configured budget but no measured total/phase elapsed time
  or last-observed provider progress. This change adds evidence for future
  incidents, not a retrospective explanation of the round543 failure.
- The exact four-argument ProjectLockCleanupTimeoutException constructor remains.
  An additional overload carries immutable diagnostics; legacy construction has
  no fabricated measurements. SQL cleanup captures monotonic CleanupElapsed,
  PhaseElapsed and fixed-stage OperationStage once at first timeout detection,
  before gate release and terminal Abort. The exception message includes these
  fields for existing log consumers. Later workers, clock advancement and repeated
  Dispose cannot mutate that snapshot. Post-completion deadline checks do not reset
  phase start, and abandoned workers cannot overwrite a different phase.
- Last-observed stages distinguish not-started, waiting, dispatch-pending,
  invoking-provider, awaiting-provider, completed and failed. They describe progress,
  not a proven timeout cause. No new timer, dependency, metric/logger callback,
  deadline increase, cause suppression or acceptance-policy change is introduced;
  external clock/provider code is never called under the progress-state lock.
- The original15 new test-method bodies were frozen before implementation and remain
  unchanged: baseline code compiled and failed14 missing-diagnostics checks, with
  one legacy-constructor pass. Manual 200ms-clock cases exercise queued work,
  synchronous blocking, pending tasks, late success/fault/throw, gate waits and late
  completion, compatibility, exception identity and frozen evidence. Abort adds500ms
  but the snapshot must retain200ms and its original phase elapsed measurement.
- The first29-command matrix is retained as28 passed/1 failed: the selected solution
  run had8808 Passed/532 NotExecuted/1 Failed. The original
  CleanupDispatcher_ReportsInUseAndSaturationByFixedPhase assertion expected an
  absolute process-global in-use gauge of1 but observed3 while other dispatcher
  test classes overlapped. Its passing focused repeats do not supersede that failure.
  Exact dispatcher owners at the sample were not traced; no sole-cause attribution
  is inferred merely from overlapping TRX intervals.
- Correct the structural test-isolation gap rather than suppress production metrics
  or loosen assertions: add only the existing ProcessTelemetryCollection attribute
  to SqlServerProjectLockLeaseTests and the new diagnostics class. Every other byte
  of the pre-existing test file, including all methods, assertions, deadlines and
  deliberate internal concurrency, remains unchanged. All other original test files
  are unchanged. The new fixture also awaits the entire real bounded-dispatcher Task,
  including admission/gauge cleanup, rather than just its provider delegate.
- Add a16th regression requiring that exclusive process-telemetry scheduling. The
  final16-test freeze precedes the existing-class metadata fix; replay against original
  production code and original scheduling compiled and failed15/passed1. Retained
  development build failures were CS9124 (explicit cleanup-origin field repair),
  CS1061 (xUnit attribute metadata rather than absent Name property), and xUnit2031
  (required Assert.Single predicate overload). None counts as a runtime regression.
- Four compilable final regressions were demonstrated by mutants: resetting phase
  start (6/6 failed), snapshot after Abort (6/6 failed), missing invocation-stage
  observation (2/6 failed,4 passed), and removing metric-fixture isolation (1/1 failed).
  All source restored in memory; no version snapshots or binary backups were created.
  The distinct final isolated29/29-command matrix passed on one unchanged inventory:
  locked restore, Release build, format, selected solution tests, direct/transitive
  NuGet audit, workflow contracts, relevant Gates, actionlint/zizmor and two fixed SQL
  repeats. Selected .NET9342 =8810 Passed/532 NotExecuted; all9326 prior raw
  name/outcome/error rows are unchanged, plus16 Passed rows. Both fixed SQL repeats
  have147 =143 Passed/4 NotExecuted. Workflow375 =371 passed/4 skipped. NuGet23
  projects report zero vulnerable rows; all23 dependency locks remain unchanged.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Evidence is classified in the existing archive under
  gate-and-test-evidence/round549-sql-cleanup-timeout-diagnostics-20260909;
  ISOLATED-FINAL-RESULT-COMPARISON-UNSEALED.json is the final comparison, not the
  earlier failed matrix. Official Microsoft TimeProvider and xUnit parallelism pages
  were fetched read-only with HTTP200 and recorded hashes after empty web-tool results;
  API guidance is not proof of a historical scheduling cause.
- No new hosted CI conclusion was obtained; the previous round's rate-limit403 is not
  a current CI/billing conclusion. The historical round543 one-second release-phase
  timeout is NOT causally repaired and its scheduling traces cannot be reconstructed.
  Real SQL/GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR and other live acceptance remain
  pending. The temporary checkout and Git metadata remain; no-local-source migration
  is incomplete. No main update, signing, release, image publication or deployment.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round548 - SQL operational cancellation isolation

- Baseline7107a0dd6a0df0303648bbe3f0195e48704eb512 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. A distinct reproducible defect let
  provider ownership-probe cancellation callbacks block the cleanup coordinator
  before its phase waits, connection-loss dispatch, and monitor-failure publication.
  The initial12 regressions on original code produced10 failures/2 passing controls.
- A helper-only CancelAsync attempt passed its initial29-command matrix but was
  NOT qualified for publication: expanded tests exposed queued trusted gate/timer
  cancellation and linked-token registration disposal waiting on provider callbacks.
  The expanded16-case run failed4/passed12; four additional settled-probe cases
  failed2/passed2. Those passing matrices and failing receipts remain retained.
- Private operational timer/gate cancellation stays synchronous. Each ownership
  probe now has an isolated notification source whose parent registrations invoke
  only trusted, nonblocking Signal callbacks; provider callbacks run asynchronously
  with faults observed. Its scope includes failure aggregation, gate release and
  MarkLost, preserving fail-closed publication and the original cause ordering.
  Parent registrations are disposed outside the controller lock. Pending probe
  operations and cancellation callbacks retain their token source without blocking
  the terminal cleanup result. Public lease-loss and cleanup-deadline isolation remain.
- An intermediate helper released its probe signal before MarkLost on failed probes:
  its focused run failed2/passed125/NotExecuted4. The final scoped design repairs
  this without changing those assertions or publishing the cause prematurely.
  Final20 regression tests cover both direct/monitor paths, blocked/throwing callbacks,
  initiating-thread trusted cancellation, pending-operation token lifetime after
  callbacks settle, and completed-operation cleanup while callbacks remain blocked.
  Only a newly added direct-probe test assumption was corrected from monitor to
  command-gate timeout, with an observed gate-admission barrier. Initial freezes and
  failures are retained; no pre-existing test source/assertion or timeout is changed.
  All20 final tests were frozen before the final source fix and remain unchanged.
- Three compilable final-source mutants were rejected: asynchronous trusted
  cancellation (2/2 failed), linked provider interruption (4/4 failed), premature
  source disposal (6/6 failed). An earlier premature-release mutant did not compile
  (CS8602) and is NOT counted as runtime detection; its receipts remain. All mutant
  source was restored in memory; no source snapshots or binary backups were made.
- Final29/29 commands passed on one unchanged source inventory: locked restore,
  Release build, format verification, selected solution tests, direct/transitive
  NuGet audit, workflow contracts, relevant CI/Replay/admission/SQL Gates,
  actionlint/zizmor and two preplanned focused SQL repeats. Selected .NET9326 =
  8794 Passed/532 NotExecuted; all9306 prior raw test-name/outcome/error rows are
  unchanged, plus20 new Passed rows. Focused SQL and both fixed repeats each have
  131 results =127 Passed/4 NotExecuted. Workflow375 =371 passed/4 skipped.
  NuGet reports23 projects and zero vulnerable rows; all23 lockfiles are unchanged.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  No deadline increase, pre-existing assertion relaxation, dependency/workflow/policy
  change, main update, signing, release, image publication or deployment is included.
  Generated evidence is classified in the existing archive under
  gate-and-test-evidence/round548-sql-operational-cancellation-isolation-20260909.
- Read-only unauthenticated GitHub Actions REST returned403 (rate limit exceeded);
  no current hosted CI conclusion was obtained, and no credential/rate-limit workaround
  or manual rerun was attempted. This is not evidence of a billing failure. The pinned
  dotnet/runtime v10.0.0 reference is not claimed latest or identical to installed10.0.11;
  regression behavior was exercised on the installed runtime.
- This is callback-path and lifetime isolation, not proof of arbitrary callback
  completion or all ThreadPool-starvation scenarios. The historical round543
  one-second SQL release-phase timeout is NOT causally repaired by these distinct
  reproductions. Live acceptance and the no-local-source migration remain incomplete.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round547 - SQL cleanup cancellation isolation

- Baseline e04152c301465c162401ccf2411752ffa66d6e1c on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. All76 unchanged-source SQL lease
  tests passed. This does NOT causally repair the historical round543 monitor
  probe-plus-gate-release failure's subsequent one-second cleanup timeout:
  its scheduling traces are still unavailable and later passes are not a repair.
- A separate, deterministically reproduced cleanup defect shared the private
  custody deadline token with provider operations. A throwing provider callback
  escaped synchronous timer delivery; a blocking callback retained that delivery
  thread. Twelve regressions frozen before the fix produced10 failures/2 passes:
  two escaping AggregateExceptions and eight blocked-delivery watchdog failures.
  They use an injected monotonic clock and manually delivered timer, not a live
  SQL server, real timer crash experiment, or ThreadPool starvation experiment.
- The command-gate and SQL-release provider now receive a separate cancellation
  notification token. Its existing asynchronous, fault-observing controller
  isolates callbacks from the private deadline used by cleanup waiters. One total
  custody timer and elapsed-time admission checks are unchanged. Abandoned tasks
  retain their token lifetime; asynchronous callbacks retain it until they settle.
  Neither callback completion nor a late callback fault replaces the stable
  terminal timeout, changes its phase/window, or starts graceful session disposal
  after a timeout. Successful cleanup releases both cancellation lifetimes.
- All12 new regressions pass. Throwing and blocked-then-returning/throwing callbacks
  are exercised at both command-gate and release, including provider settlement
  before/after callback unblocking, retained token access, stable repeated disposal
  exception identity, abort counts, and successful-cleanup noncancellation.
  Separate gate-token, release-token and omitted-provider-lifetime-release source
  mutants were caught, then the source was restored in memory without backups.
  Every pre-existing test file and the new regression's frozen hash are unchanged.
- The final29-command matrix passed29/29 on an identical source inventory:
  locked restore, Release build, format, selected solution tests, NuGet
  direct/transitive audit, workflow contracts, relevant CI/Replay/admission/SQL
  Gates, actionlint/zizmor, and two fixed SQL repeats. Selected .NET totals9306:
  8774 Passed/532 NotExecuted (Unit6877/5; Integration1897/527). All9294 prior raw
  test-name/outcome/error rows are unchanged, plus12 new Passed rows. Focused SQL
  scope and both fixed repeats each report107 Passed/4 NotExecuted, total111.
  NuGet reports23 projects and zero vulnerable rows; all23 lockfiles are unchanged.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  No deadline increase, assertion relaxation, dependency/workflow/policy change,
  main-branch update, signing, release, image publication or deployment is included.
  Generated evidence is classified under the existing archive's
  gate-and-test-evidence/round547-sql-cleanup-cancellation-isolation-20260909.
- This is callback isolation, not a bound on arbitrary provider callbacks or all
  ThreadPool-starvation behavior. Historical SQL timing diagnosis, real remote
  acceptance and the no-local-source migration remain incomplete.
  Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round546 - rejected canonical string allocation

- Baseline c2acfa17e98e8b0ca5b24a4e9b338abaa44aaa53 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. The unchanged-source focused90
  tests passed; this did not erase round543's newlines/nfc300000 allocation failures.
  Isolated-process warm/held-pool comparisons reproduce a mechanism for both:
  warm allocation about1800000 bytes versus9157248 (newlines) and4963016 (nfc)
  under retained UTF8 buffers, exceeding unchanged4290296/3120358 ceilings.
  Separate fresh stage-only probes attribute the extra allocations to serialization
  and JSON unescaping. The historical round543 per-rent traces were not captured;
  these controlled reproductions are not a reconstruction of those exact executions.
- Rejection of well-formed, statically string/object scalar inputs can now count
  normalized text without serializing/decoding an intermediate UTF8 DOM. Other
  static types (including string-as-enumerable), malformed UTF16, admitted values,
  DTOs and caller-owned documents retain the original frozen-document pipeline.
  Negative limits, exact escaped UTF16 counts and full validation remain intact.
- A deliberately stronger byte/char/int pool contrast exposed an incomplete first
  fix: newlines still allocated4793616 >4290296 because CRLF replacement rented
  growing match-index arrays. This failure is retained. CRLF/CR-only normalization
  now calculates exact replacement length and fills one string before unchanged
  NFC normalization; Unicode line separators are not broadened into line breaks.
  This also removes those index rentals from nested strings/property names/paths.
-34 frozen-before-fix regression tests passed. The first27 on the original code
  produced18 failures/9 passes (all16 UTF8-rent guards and both300000 allocation
  guards failed); the subsequent7 on the incomplete first fix produced2 failures/
  5 passes. Real-rent positive controls prevent a disabled observer passing silently.
  Coverage includes all UTF16 code units, sampled surrogate pairs, all short CR/LF
  combinations with Unicode/error contrasts, static interfaces, exact boundaries,
  normalization shortening, retained pools and nested getter-once semantics.
  Three separate source mutants (static-type guard, UTF16 guard, NFC omission) were
  rejected by the tests; source was restored without source/binary backups.
  Every pre-existing test source file and both new tests' frozen hashes are unchanged.
- Final plain byte-pool-pressure probes allocate600048 bytes for newlines and600144
  for nfc. With all three relevant pool types retained, allocation is600048 and
  2697320 respectively, still below the same4290296 and3120358 reference ceilings.
  All eight final plain/instrumented probes preserve count, rejection and null output.
  These are synchronous managed-allocation observations, not a bound on arbitrary
  DTOs, general DOMs, input normalization, process memory or concurrent RSS. Diagnostic
  post-admission stage fields measure the retained reference pipeline, not the new
  production newline helper; the bounded field invokes actual production code.
- The final frozen37-command matrix passed37/37 on one unchanged source inventory:
  locked restore, Release build, format verification, full selected .NET tests,
  direct/transitive audit, workflow contracts and relevant CI/Replay/admission Gates,
  actionlint/zizmor, two fixed canonical repeats and eight allocation probes.
  A preparatory wildcard-import alias error occurred before matrix creation/run;
  its FileNotFoundError record is retained. It changed no source and no prior result
  was overwritten. Expected red/mutation failures and the incomplete first fix are
  not represented as an all-green development history.
- Selected .NET:9294 results =8762 Passed/532 NotExecuted. Unit6882 =6877 Passed/
  5 NotExecuted; Integration2412 =1885 Passed/527 NotExecuted. All9260 original
  raw name/outcome/error rows match round545 exactly, plus34 new Passed rows.
  Complete canonical scope273/273 passed, and both fixed repeats passed273/273.
  Workflow375 =371 passed/4 skipped. NuGet23 projects have zero reported vulnerable
  direct/transitive rows; all23 lockfiles and audit fail-closed settings are unchanged.
- Replay is unchanged: openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  No SQL, workflow, dependency, permission or deployment configuration was changed.
  The round543 SQL lease-cleanup timeout still lacks a causal repair; later passing
  runs do not close it. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance
  and the no-local-source migration remain incomplete. Existing checkout/.git remain;
  no CRM/unproven user files, new checkouts, source ZIPs, version or binary backups.
- Evidence is classified under
  F:\kakou-agent-generated-archive-20260902\gate-and-test-evidence\round546-canonical-root-string-admission-20260909;
  ordinary work notes remain in the matching organization-reports directory.
- Overall status: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round545 - inherited-pipe fixture launch cwd ownership

- Baseline 6f0ac8304eb361227b27287b04da77b1bc002e58 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. The two Windows inherited-pipe
  fixtures could fail TemporaryDirectory cleanup with WinError32. A completion
  marker did not prove process exit or release of a separate venv launcher's cwd.
- Six controlled owned-process cases (three fixed contrasts, twice each) establish
  the local cause: venv launcher and interpreter have distinct PIDs/images and are
  both live; in-interpreter chdir still leaves the launch directory locked twice.
  The existing base interpreter with chdir, and venv launch with an explicit outside
  cwd, each allow removal while alive twice. All owned processes were explicitly
  released and bounded-waited, exiting zero with empty stderr. No process scanning,
  unrelated process termination, installations or permission changes occurred.
- A shared test-only fixture builder sets the descendant cwd at Popen launch to the
  resolved fixture parent and publishes an absolute, complete atomic marker. It
  retains sys.executable, -B/-c, the original two-second sleep and inherited stdout
  and stderr. All115 assertion-call ASTs in the two original test modules remain
  unchanged; their flows match after removing only the helper import and fixture
  command construction. Original0.5-second deadlines and6-second marker waits remain.
  Production/runtime code, verifier policy, limits and C# tests are unchanged.
- Eight new regression tests cover exact argv/pipe/delay, launch cwd, atomic marker,
  removal while a deliberately held descendant is still alive, Unicode/space/shell
  metacharacter paths, Windows negative controls and a direct-interpreter contrast.
  V1's path-inequality guard could falsely infer a separate launcher. An archive-only
  existing-base-interpreter contrast demonstrated this failure before publication;
  V2 atomically reports the actual interpreter PID and only applies the redirector
  assertion when a distinct launcher PID is observed. All30 V1 assertion calls remain.
  The existing venv passes8/8; the existing base interpreter passes7/8 with exactly
  one observed-same-PID redirector-only skip, still releasing/reaping in finally.
- Exact committed fixture construction statements were compiled in memory without
  changing their ASTs. The five positive regressions reject the shared baseline
  with4 failures and the native baseline with3 failures, each including two held-live
  WinError32 failures. V2 retains these exact red outcomes. Four in-memory mutants
  (missing cwd, inside cwd, relative marker, non-atomic marker) are all detected.
  No committed test assertion, deadline, allocation ceiling or exclusion is relaxed.
- Initial fixed48-command matrix is retained:47 pass and1 failure. Its native Windows
  manifest command accidentally retained round544's external artifact root/attempt ID;
  the existing fail-closed Gate correctly refused reuse. No new native validation
  occurred in that attempt and all seven prior payload hashes remain intact. The
  final plan uses a fresh round545 root/attempt ID; no old evidence was moved/deleted
  and no Gate code was altered to bypass this refusal. All first-matrix source inputs
  were identical; the portability amendment occurred only after all48 completed.
- Final frozen49-command matrix on V2 inputs has48 passes and1 caller-preparation
  failure: the dedicated external artifact parent had not been created. The Gate
  correctly refused to create arbitrary configured ancestors. After reading that
  contract, one explicit supplemental native command used a newly created, verified
  physical parent and passed on identical source. Both preparation failures remain
  recorded; this is not an all-green49-command matrix or a waiver of the failed runs.
  All expected current scopes have passing receipts, including the existing base
  interpreter suite. Five fixed repeats of the original
  inherited-pipe test pair all pass; these are a declared matrix, not retry-until-pass.
  Shared engine29/29, native capture30/30, deadline17/17 and its three fixed repeats,
  Node consumers213/213, native launch16/16, Kubernetes528/528 and companion16
  (15 pass/1 unavailable symlink skip) pass. Workflow375 =371 pass/4 skip.
- Full Unit6848 =6843 Passed/5 NotExecuted; identical selected Integration filter2412
  =1885 Passed/527 NotExecuted. All9260 raw name/outcome/error multiset rows exactly
  match round544. Locked restore, Release build, format, static Gates, actionlint
  and strict offline zizmor pass. The actual Windows native manifest Gate validates
  56 strict-schema resources and seven payload hashes; this is local render/schema/
  lint evidence, not cluster or production process-tree containment acceptance.
- Fresh NuGet direct/transitive vulnerability audit covers exactly23 solution projects
  with zero vulnerable rows and no audit errors; all23 lockfiles are unchanged.
  Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Only the observed inherited-pipe fixture cwd ownership failure is causally addressed.
  Round543 SQL lease release-deadline failure and two canonical allocation failures
  remain unresolved: later green runs do not establish their causes or repairs.
  The532 C# NotExecuted rows, other platforms and GitHub/Azure/Kubernetes/SQL/OIDC/
  Sigstore/GHCR live acceptance remain open. No signing, release, deployment or manual
  hosted rerun occurred. Evidence/notes remain classified under
  round545-descendant-fixture-launch-cwd-20260909 in the existing generated archive.
  No new source/version/binary snapshots or CRM/user-file changes. Temporary checkout
  and Git metadata still exist; no-local-source migration and the production objective
  remain active/incomplete. Work-branch source storage is not production acceptance.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round544 - reject late native verifier completion

- Baseline 7b7b35ee47aea3e45910a138ec3ea8f78ce0a56b on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. An already-completed future could
  bypass asyncio wait_for with no remaining time. The shared bounded verifier now
  materializes complete bounded output, then checks the original monotonic deadline
  immediately before result admission. Observed time at or after the deadline rejects;
  delayed timer/EOF delivery and nonzero child exit cannot authorize late output.
  The native CLI retains timeout124 and forwards no partial/private captured bytes.
- Earlier capture failure reasons remain unchanged; cleanup failure still dominates.
  No timeout, output cap, child argv, executable pinning, stdin policy or cleanup
  budget changes. All engine definitions outside _run are AST-identical. This is a
  fail-closed result admission rule, not synchronous hard-real-time isolation or
  process-tree containment. Full Kubernetes source Gate and two additive C# source
  assertions protect the new boundary; all prior assertions remain.
- Added17 deterministic tests (12 behavior,5 source contracts), using a manual engine
  clock while exercising the actual coroutine and asyncio wait_for. Frozen baseline
  V2 has6 behavior and4 missing-source-guard failures,7 passes,0 errors. V1 had a
  StringIO test fixture lacking the binary output adapter; V2 mocks that adapter and
  adds assert_not_called without dropping prior assertions. All17 now pass, including
  three further fixed repeats. Four in-memory runtime mutants are detected: deletion,
  relaxed equality, deadline rebasing and checking before result materialization.
- Initial42-command validation is preserved with12 failed commands. Editing
  accidentally introduced CRLF into five LF source files, causing formatter/text
  and source-contract failures, including the existing C# raw-string workflow regex.
  After all first-run receipts completed, only CRLF bytes were restored to LF.
  Python ASTs and all assertions were preserved (freeze V3); no regex, deadline,
  ceiling or exclusion was relaxed. All42 commands then ran on identical corrected
  repository inputs with unique receipts:40 pass,2 fail. Do not call this a green Gate.
- The two remaining failures are WinError32 TemporaryDirectory cleanup errors in
  the unchanged shared and native inherited-descendant-pipe fixtures: shared engine
  scope29 =28 pass/1 error; native capture scope30 =29 pass/1 error. A fixed five-run
  in-memory committed-baseline shared fixture matrix reproduced2 WinError32 errors
  and3 passes. The analogous native fixture baseline matrix passed5/5 with only its
  outer CLI launcher bootstrapped; it did NOT reproduce that error or establish its
  cause. The native14-case behavior scope passed three corrected-run repeats, but
  neither fixture failure is fixed or waived. Prior round543 SQL cleanup deadline
  and two canonical allocation failures also remain unresolved; their runtime and
  tests are untouched. Passing repeats are evidence, not a causal repair.
- Corrected full Unit:6848 =6843 Passed/0 Failed/5 NotExecuted. Identical selected
  Integration filter:2412 =1885 Passed/0 Failed/527 NotExecuted. All9260 raw
  name/outcome/error multiset rows exactly match round543, with no new exclusions.
  Forced locked restore, Release build (zero warnings/errors), format, inherited
  static Gates, actionlint and strict offline zizmor pass. Python workflow375
  =371 pass/4 skip; native launch/admission16/16; shared Node consumers213/213;
  full Kubernetes contract528/528; companion16 =15 pass/1 unavailable symlink skip.
  Actual Windows native manifest Gate passes56 strict-schema resources with7 payload
  hashes verified. This is local render/schema/lint evidence, not cluster acceptance.
- Fresh direct/transitive NuGet vulnerability audit covers exactly23 solution
  projects with zero vulnerable rows and no audit errors; all23 locks are unchanged.
  Production C# runtime and all existing runtime tests retain baseline bytes.
  Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Scope remains incomplete: the two Windows fixture failures, three unresolved
  round543 broad-run failures,532 C# NotExecuted rows, other platform coverage and
  all GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR live production acceptance.
  No signing, release, deployment or manual hosted rerun occurred. Evidence and
  notes stay classified in the existing generated-output archive under
  round544-native-monotonic-deadline-20260909; first-run failures are retained.
  Existing temporary checkout only, no extra source/version/binary snapshots or
  CRM/user-file changes. No-local-source migration and the production goal remain
  active/incomplete; storing this revision on the work branch is not acceptance.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round543 - bound native Gate diagnostics and cleanup

- Baseline aab32e213e8cee6bb3695924dd8b3b2d514afa00 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. The native Kubernetes schema runner
  used unbounded communicate output and an unbounded second communicate after kill.
  It now reuses the existing bounded verifier transport rather than a second collector.
- Stdout and stderr each have a fixed4MiB budget; overflow rejects instead of
  truncating into success. Partial bytes are never forwarded after a failed run.
  The deadline covers launch, owned-child exit and both pipe EOFs, with a separate
  maximum5-second cleanup wait. Parent pipe endpoints close without waiting for
  descendant EOF. Descendants are not discovered/killed: this is not process-tree
  containment or a wall-clock guarantee for synchronous OS launch/output consumers.
- Fixed redacted errors gain typed reasons: timeout remains124, unsafe Windows
  executable126, missing/start failure127, capture/cleanup failure125. Cleanup
  failure dominates even prior success/timeout. Exact resolved native executable
  pinning, original argv, no shell, closed stdin and complete binary output/nonzero
  exit behavior are preserved. Admission, argument parsing and forwarding function
  ASTs are unchanged; the shared verifier exception class and fixed message remain.
- Added30 tests:14 actual capture/reason/pinning/cleanup cases and16 source mutation
  and full-Gate wiring cases. Both existing workflows discover these test files.
  The original5 CLI and29 shared engine cases remain byte-identical. Existing11
  admission cases retain their matrix; only6 mocked cases move to the real adapter
  boundary and assert its timeout/capacity/pinning inputs. All5 actual Windows cases
  are unchanged. The old process.kill mutation and C# source assertions are replaced
  by stronger owned-transport close, total deadline, output bounds and cleanup checks,
  not removed without equivalents. No test names, exclusions or fail-closed policy
  are removed. The full repository Gate requires both real implementation sources.
- Red records are retained: initial13 tests produced6 failure and7 error entries;
 16 source cases produced4 failure and12 error entries; the additional cleanup
  case separately failed. A later actual test exposed WinError32 in its own fixture:
  the completion marker could appear before the descendant released its Windows cwd.
  Only that new fixture changed to release cwd before atomic marker publication;
  every assertion AST is unchanged. The amended fixture still fails against the
  committed unbounded runner executed in memory, without an extra source copy.
  Final30/30 pass; the14 behavior cases also pass three further repeated runs.
- Final full Unit:6848 =6843 Passed/0 Failed/5 NotExecuted. Identical selected
  Integration filter:2412 =1885 Passed/0 Failed/527 NotExecuted. All9260 raw
  name/outcome/error multiset rows exactly match round542; no new skips/exclusions.
  The first broad attempt did have3 failures: one SQL lease cleanup deadline and
  two canonical JSON allocation assertions. Three isolated repeats of the SQL case
  and all16 allocation cases pass, as does the final broad run, with those runtime
  and test files unchanged. Their causes remain unresolved, not fixed or waived.
- All38 final-plan/supplement commands pass on identical repository inputs: forced
  locked restore, solution Release build (zero warnings/errors), format verification,
  broad tests, inherited static Gates, actionlint and strict offline zizmor.
  Python workflow375 =371 pass/4 skip; native runner/admission16/16; shared engine29/29;
  Node verifier consumers213/213; full Kubernetes contract/companion matrix544 =543
  pass/1 unavailable unprivileged-symlink skip. Actual Windows native manifest Gate
  passes56 strict-schema resources and7 verified payload hashes using the explicit
  native interpreter and existing checksum-verified tool cache. This is local render,
  schema and lint evidence, not live cluster admission or acceptance.
- Fresh NuGet audit covers exactly23 solution projects, direct and transitive, with
  zero vulnerable rows and no audit errors; all23 dependency locks remain unchanged.
  Replay stays openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  All production C# runtime files, including catalog, transport/JSON and formatter,
  retain their round542 bytes. Upstream documentation retrieval returned no usable
  content; implementation claims rely on the actual local tests, not presumed docs.
- Scope limits remain:532 C# NotExecuted rows, the3 initial broad failures requiring
  diagnosis, other prior platform failures, and all hosted/live production acceptance.
  No GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR live acceptance, signing, release
  or deployment occurred. Existing temporary checkout only; no extra source snapshot,
  version/binary backup, unrelated-user-file deletion or CRM changes. Generated
  evidence stays in the existing classified archive (round543-bounded-native-capture;
  final TRX is in the sibling round543-final-native-capture evidence directory as
  recorded by its actual command). The attempted evidence relocation was denied and
  not retried. No-local-source migration and the overall production goal remain open.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round542 - detach catalog cancellation context boundaries

- Baseline 8bb399e3294fc74c34f72fa4b53bbf6e5b0ba8ba on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. Actual round539 failure messages
  were reproduced: all14 model-catalog soft-deadline/fault-observer context failures.
- The soft-deadline coroutine now starts on a detached Task.Run under synchronous
  ExecutionContext-flow suppression, including already-completed deadlines. Its
  async body never holds AsyncFlowControl across await. The cancellation fault
  observer separately suppresses capture and disallows inline execution; a pending
  or already-failed antecedent cannot run a logger in its registering/completing
  caller's context. TaskScheduler.Default and OnlyOnFaulted remain explicit.
- Changes are confined to these two scheduling boundaries. Request/cache logic,
  physical single-flight ownership, callback lifetime, cancellation source disposal,
  validation/transport limits and existing fault/cancellation outcomes are retained.
  All inherited test files and every production validator/workflow are unchanged.
  No inherited assertion, test exclusion or fail-closed Gate was relaxed.
- Added8 frozen cases:4 prove a blocking/throwing log provider cannot block either
  registering or completing caller;4 prove ordinary CancellationToken.Register
  callbacks keep their own AsyncLocal/Activity/logging scope rather than the
  deadline callers' state. These supplement the existing unsafe-registration and
  actual private-coroutine/observer tests, not a replacement cancellation algorithm.
- Red: catalog67 =49 pass/18 fail (14 inherited plus4 new blocking-log failures).
  Green:67/67, then three further67/67 runs. Frozen tests are byte-identical between
  red and green. The first read-only comparison incorrectly assumed globally unique
  TRX display names; it was corrected to multisets without modifying test results.
- Fresh full Unit:6848 =6843 Passed/0 Failed/5 NotExecuted. Same selected Integration
  filter as round539:2412 =1885 Passed/0 Failed/527 NotExecuted. All9260 raw
  name/outcome/error rows match the previous9252 except the14 expected fixes and
  the8 added passes. No new skips/exclusions. Integration is selected, not full/live.
- All33 final-plan commands pass on identical repository inputs: forced locked
  restore, solution Release build and format verification, broad and repeated tests,
  inherited static Gates, actionlint, strict offline zizmor, Python workflow375
  (371 pass/4 skip), native runner/admission16/16 and bounded verifier29/29.
  Fresh NuGet audit covers exactly23 solution projects, direct and transitive, with
  zero vulnerable rows and no audit errors; all23 dependency locks remain unchanged.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Reviewed manifest, transport/JSON handler and formatter bytes are unchanged.
  Model-catalog source deliberately changes from34d442dc0fc16407e88ea89d880ff5990bfa47968c6d25385e6fd46d41b34c4e
  to12350193e53d69579199c0bc6b3aab700f601ce9fc3ad7426c2bc3189d69bacb;
  that source-file hash is not the Replay manifest SHA. Discovery is not a durable
  replay operation. Do not describe all previously recorded source hashes as unchanged.
- Scope limits:532 C# NotExecuted rows remain. Native Kubernetes manifest and its
  unchanged mutation matrix were not rerun; round541 evidence is historical here.
  Other prior native-resource failures and bounded native capture/post-kill cleanup
  remain open. Documentation retrieval supplied no usable upstream content; causal
  claims here rest on actual local tests, not presumed upstream implementation.
  No hosted/live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance, signing,
  release or deployment occurred. Overall production goal remains incomplete.
- Existing temporary checkout only; no extra local source copy, version snapshot,
  binary backup, unrelated-file deletion or CRM changes. Classified evidence is in
  the existing archive's round542-catalog-cancellation-context-20260909 directory.
  Requested no-local-source end state remains an incomplete migration as above.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round541 - explicit Windows Gate interpreter selection

- Baseline 1ff9bdeced163cc5e6cf42d269cd0e131e200ec8 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. Local isolation exposed Win32 error8
  behind round539's PowerShell StandardOutputEncoding startup failure. Of six prior
  environment overrides, only PATH reproduced it. Parent PATH inputs32000/32434
  produced successful native capture, while32564 produced the failure; effective
  child PowerShell PATH lengths were32090/32524/32654 respectively. This is local
  causal evidence, not a universal OS limit or proof about all earlier native errors.
- The Windows manifest Gate accepts optional -PythonExecutable with a fully qualified
  native .exe file. It pins the canonical file/final symlink target, rejects missing,
  non-native or relative explicit targets without fallback, and never changes PATH.
  Omit the option to retain the original python.exe lookup. Explicit interpreter
  selection avoids prepending a venv to an already oversized inherited PATH.
- The production change is exactly one parameter, one resolver and one assignment.
  Reversing those edits reproduces the committed script byte-for-byte. Every existing
  validator, workflow, inherited Python/C# test, tool/schema hash and dependency lock
  is unchanged; no Gate/assertion was removed or relaxed.
- 9 frozen additive Windows tests cover binding/callsite, actual native invocation
  with literal metacharacters, no-PATH-lookup/no-mutation explicit selection, default
  lookup, invalid/missing/directory/script rejection and path canonicalization.
  Baseline tests rejected the missing resolver. Final: 8 pass/1 skip; real symlink
  creation is unavailable without extra privileges, so that test remains skipped.
  No permission change or claim that real symlink behavior was exercised.
- The actual Windows Gate passed using the explicit interpreter and unchanged
  inherited PATH, verified cached tool hashes, both deployment renders, security lint
  and strict schema validation: 56 valid/0 invalid/0 errors/0 skipped. All7 artifact
  payload hashes/lengths and the passed attempt were verified. A separate invocation
  with a .cmd target failed before interpreter fallback or artifact preparation;
  its marker was absent and the previous artifact files remained unchanged.
- Retained setup failure: the first explicit-interpreter Gate reached the real
  artifact validator but rejected a missing external output-root directory. Only
  after creating that verified archive child was a distinct attempt run successfully.
  A negative-control review initially mismatched PowerShell display line wrapping;
  the same raw rejection was then verified without a Gate rerun or source change.
- Full Kubernetes source suite: 544 total = 543 pass/1 skip (all535 inherited pass).
  Targeted C# ProductionWorkflowContractTests: 52/52 pass; raw name/outcome/error rows
  exactly match round540. All31 final-plan commands pass on identical source inputs.
  Python workflow contracts: 375 = 371 pass/4 skip; native runner/admission16/16 and
  separate bounded-verifier29/29 pass. Existing static Gates, actionlint and strict
  offline zizmor pass. Fresh forced locked restore and23-project direct/transitive
  NuGet vulnerability audit pass with zero vulnerable rows; all23 locks unchanged.
- Scope limits: full C# suites were not rerun. Latest full round539 evidence remains
  Unit6840 = 6821 Passed/14 Failed/5 NotExecuted and selected Integration2412 =
  1885 Passed/527 NotExecuted. The14 failures are not fixed or waived. This round
  addresses the supported explicit-interpreter invocation, not every possible
  environmental launch failure; earlier native-resource failure causes remain open.
  Native capture buffers and the post-kill wait also remain unbounded.
- Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
  Protected model-catalog/formatter source hashes are unchanged. No signing, release,
  deployment, hosted rerun or live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
  production acceptance was performed. The temporary-checkout migration limitation
  above remains; no extra local source copy or user-file deletion was made.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round540 - restore Kubernetes ordering-mutation coverage

- Baseline ba0e727c363a7065ff9ced549b16bd845a7517c4 on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. Fixed the round539 Kubernetes test
  failure: its hard-coded mandatory-SQL step omitted the current step id, TRX logger
  and diagnostic results directory, so mutation construction failed before validation.
- The test now swaps complete steps selected by unique names inside the unique
  test-build-scan job. All step arguments, environment, ids and intervening steps are
  retained. Missing/duplicate mappings, jobs or steps and reversed/cross-job matches
  fail before writing. The helper supports the repository's LF, unquoted-name fixture
  convention; it is test-only, not a general YAML parser or production admission policy.
- All 528 inherited test names remain. The ordering test's expected rejection is
  unchanged; only its mutation construction changed. Every other inherited method
  has an identical AST. Production validator, workflows, C# source, dependencies and
  protected Replay files are unchanged. No inherited assertion, exclusion or Gate
  condition was removed or relaxed to obtain green results.
- 7 additive tests cover complete-block argument drift, job/top-level boundaries,
  ambiguity/reversal/cross-job rejection, actual validator reachability and false-pass
  controls. Bypassing only the real manifest-before-SQL comparison is detected by the
  inherited assertion; an unrelated ValueError cannot satisfy the expected message.
  Helper-scaffold red kept the old inherited test unchanged: 8 tests, 4 pass/4 fail,
  including 3 new checks proving the validator was never reached. The frozen helper
  and additive tests are identical in final green; targeted 8/8 and discovery 7/7 pass.
- Full Kubernetes source suite: 535/535 pass (528 inherited + 7 additive). All 30
  final-plan commands pass on identical repository inputs: locked forced restore,
  52 C# production-workflow tests, 19 inherited static Gates plus Kubernetes static
  Gate, actionlint, offline strict zizmor, Python workflow contracts 375=371pass/4skip,
  native runner tests 16/16 and separate verifier tests 29/29. Fresh 23-project NuGet
  direct/transitive vulnerability audit has zero vulnerable rows; all 23 locks match.
- The 52 C# result name/outcome/error multisets exactly match round539. The full C#
  suite was NOT rerun for this test-only repair. Latest full evidence remains round539:
  Unit 6840=6821pass/14fail/5NotExecuted; selected Integration 2412=1885pass/527NotExecuted.
  The 14 failures are not fixed or waived by this green targeted validation.
- The separate Windows native manifest Gate failure from round539 remains unresolved:
  PowerShell artifact preparation reports a StandardOutputEncoding launch/capture
  error before the native runner. It was not retried or reclassified as a pass here.
  Captured-output/post-kill wait bounds, prior native-resource failure causation and
  actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance also remain open.
- Delivery is limited to two test files and this status. Source versions belong in
  GitHub; only the explicitly authorized existing checkout is used temporarily, with
  evidence/build output classified in the existing archive. No additional source
  copies/version backups, user-file deletion, Git-metadata deletion retry, CRM work,
  main/force/tags/signing/release/deployment/manual hosted rerun or environment security
  setting changes. The zero-local-source migration and overall production goal remain
  incomplete. Replay remains:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round539 - Windows native launch admission

- Baseline ef123897a0249130c730ded8c8c5b12b3fe7a8ee on the existing nondefault
  codex/sql-fixture-cleanup-reliability branch. This is an independent launch-admission
  fix, not a reintroduction of round538's rejected bounded-output implementation.
- Windows command lookup now resolves the existing canonical target, admits only
  case-insensitive .exe/.com paths, and pins that exact path in the actual Popen
  executable parameter. Batch/script targets return126 before launch with a fixed
  redacted diagnostic. Missing/OS errors retain127; initial timeout retains124.
  Original argv, shell=False, DEVNULL, and actual Popen/communicate/kill contracts
  remain; POSIX search behavior is not rewritten. This is not a process sandbox,
  executable trust verification, filesystem-race closure or interpreter prohibition.
- 11 additive tests plus 5 inherited runner tests pass 16/16. Actual workflow-style
  discovery passes11/11 without workflow edits. Native Windows fixtures cover real
  batch rejection, PATH selection, native launches and literal shell metacharacters;
  symlink/COM and POSIX behavior have mock coverage only, not live platform acceptance.
  Corrected-fixture baseline red, implemented green, two independent allowlist/pinning
  mutations and restored green use frozen test assertions. Earlier red mock-setup
  errors are retained, not counted as enforcement proof. Separate verifier tests29pass.
- All32final-plan commands completed:30exit0 and2exit1. Locked forced restore,
  Release build (0warnings/errors), verify-only format,19inherited static Gates,
  Kubernetes static Gate, actionlint and offline strict zizmor pass. Python workflow
  contracts375=371pass/4skip; Windows custody54pass.23-project direct/transitive NuGet
  vulnerability audit has zero vulnerable rows; all23lockfiles are unchanged.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2412=
  1885pass/527NotExecuted. All9252raw name/outcome/error multiset rows exactly match536.
  The14existing Unit failures remain blockers. This comparison does not establish
  the cause or permanent resolution of538's4native process/resource failures.
- Kubernetes source-contract suite528=527pass/1fail. The failing inherited test is
  test_rejects_production_manifest_gate_after_full_dotnet_test: its full-test swap
  fragment occurs0times, so fixture setup rejects the mutation before validator
  execution. The manifest fragment occurs1time. Both inherited test and workflow
  bytes exactly match baseline HEAD; neither was changed to pass this feature.
  Preserve the failure and repair this coverage gap separately; the suite is NOT green.
- Separate Windows native manifest Gate exits1 during artifact preparation at
  validate_kubernetes_manifests.ps1:239, before the changed runner or validators.
  PowerShell reports StandardOutputEncoding is only supported when standard output
  is redirected. A no-repository Python-launch/capture control reproduces the same
  error; direct Python artifact-CLI help passes. Exact root cause is NOT established.
  No successful native-manifest, hosted-workflow or live-cluster acceptance is claimed.
- Captured output and post-kill second communicate remain unbounded. The docstring
  now accurately promises only an initial wait bound; round538's substantive timeout
  and cleanup gaps are still open. No inherited test assertions, exclusions, release
  requirements, SQL policies, protected files, dependency locks or Replay were changed:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Delivery scope is the runner, additive tests, launch-admission documentation and
  this status only. Source versions go to the explicit nondefault GitHub branch;
  local evidence/build output stays classified in the existing generated archive.
  The one authorized active checkout/Git metadata remain temporarily. No additional
  version backups, user-file deletion, main/force/tags/signing/release/deployment,
  manual hosted rerun, credentials/permissions/TLS/protocol/billing changes or
  SQL/container installation. Only CRM was paused; the Agent goal remains incomplete.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round538 — candidate rejected and withdrawn

- Observed 2026-09-08T14:29:07.174189+00:00. No native-validator feature is delivered. The candidate's
  bounded asyncio capture/cleanup implementation conflicted with an inherited C#
  production workflow assertion requiring the old Popen/communicate implementation.
  No inherited assertion, exclusion or fail-closed requirement was changed to pass it.
- Candidate full Unit6840=6816pass/19fail/5NotExecuted, versus536's
  6821pass/14fail/5NotExecuted. Raw name/outcome/error multisets retain all14prior
  failures and change exactly5previously passed rows: the implementation conflict,
  one native abnormal exit and three Git worktree/clone process errors. A Git error
  reports insufficient spawn resources; causation for those4errors is NOT established.
  Do not call this inherited-results equality or discard it as infrastructure noise.
- Selected Integration2412=1885pass/527NotExecuted exactly matches536. Related300
  pass twice;54custody and Python375=371pass/4skip pass. Locked forced restore,
  Release build and verify-only format pass.23-project direct/transitive NuGet audit
  has zero vulnerable rows and23unchanged locks. These do not override the failures.
- The35-command final plan is NOT complete/passed:24commands were observed,including
  the later39-test native check;11remain unexecuted. Text hygiene rejected the newly
  authored document's CR bytes. The last native run is38pass/1error: the inherited-pipe
  fixture again hit Windows temporary-directory teardown WinError32 despite its prior
  cwd correction. Earlier34green/red/mutation receipts are retained but are NOT final
  successful fixture acceptance. No retry, ignored teardown error or deadline relaxation.
- Withdrew only6hash-verified owned changes: restored the2tracked runtime/Gate files
  and removed the3new tests and1new document.1333source hashes matched536 exactly;
  no candidate implementation was staged,committed or pushed. After restoration,
  the previously conflicting inherited C#test passes1/1,the original runner tests
  pass5/5,and the Kubernetes static source Gate passes. This is not a full-suite rerun;
  the4native process/resource failures are not established resolved.
- Runtime unbounded-output/second-communicate risk therefore REMAINS UNFIXED. A future
  proposal must explicitly reconcile the inherited implementation contract and reliably
  manage its test-child lifecycle,not insert fake source fragments or weaken assertions.
  Full Kubernetes Python/native Windows manifest tests,remaining Gates/lints and the
  diagnostic export were not run on the rejected candidate. No live cluster test ran.
- This publication is documentation/status ONLY. Five post-status checks are required
  before publication;no new runtime acceptance claim. Production source,dependencies,
  inherited tests,SQL policies,protected files and Replay are unchanged from536:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Round537's denied unconnected telemetry scaffold also remains withdrawn; its denial
  cause is unknown,not established as command length. Preserve all recorded denials,
  including533and537. Agent goal remains incomplete;only CRM is paused. No source
  snapshots,duplicate checkouts,ZIPs,binary backups,user-file deletion,main/force/tags/
  signing/release/deployment/hosted rerun,credential/billing/permission/TLS/protocol
  changes or SQL/container installation. Existing active checkout/Git metadata remain;
  the requested zero-local-code end state is NOT achieved.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round536 — finite SQL conversation payload queue wait

- Observed 2026-09-08T13:27:27.781198+00:00; baseline924d1c18 on the existing nondefault
  branch. Added captured MaxPayloadQueueWaitMilliseconds: default30000, range1..120000.
  Invalid configuration fails closed; host uses its injected TimeProvider. Store/gate
  byte/count/deadline mismatch is rejected. Mutable options cannot widen the snapshot.
- One-shot timer only for admitted waiters; no immediate-grant or queue-full timers.
  Elapsed monotonic time (not UTC) is checked during timer callbacks, release dispatch
  and new admissions. Delayed callbacks cannot grant expired work. Early callbacks
  re-arm. Initialization/rearm failures reclaim waiting ownership, retaining original
  infrastructure errors. Timer-disposal errors cannot hide a granted lease; cancellation
  registration disposal occurs outside the lock. FIFO/count cap/token identity and
  exactly-once byte lease ownership remain. Stale callbacks never revoke a granted lease.
- Only typed pre-SQL queue expiration becomes GET/POST503 with canonical correlation
  and advisory Retry-After5. Static detail says to reuse Idempotency-Key on write retries.
  Generic TimeoutException, SQL errors, ambiguous writes and cancellation are not
  reclassified. No retries, new dependencies, queue metrics or SQL/cleanup timeout added.
-45new tests;300related (255inherited+45new) pass, including actual System timer,
  deterministic boundary/UTC-jump/delayed/stale/cancellation/error/race checks, captured
  configuration, real SQL memory with no-network sentinel, and actual TestServer routes.
  SQL opens are zero on timeouts. This is NOT live SQL or deployed load evidence.
- API/config-scaffolded pre-enforcement red:27new failures/18controls and255inherited
  passes;not untouched baseline. Frozen-test expiration-decision-only mutation:
  15new failures/30controls and255inherited passes. Exact source restored;300green.
  Verify-only format found12new-fixture initializer whitespace diagnostics. Prior
  whitespace-only preparation had been a no-op. Formatted ONLY that new fixture;
  exact non-whitespace bytes, literals and comments are unchanged. Original freeze and
  failed-format receipts remain. Reconstructed original scaffold SHA matched the first
  red; red/green/mutation/restored-green all reran with exact formatted test bytes.
- Locked forced restore, Release build0warnings/errors, verify-only format pass.
  23-project direct/transitive NuGet vulnerability audit:zero vulnerable rows;23locks
  unchanged.19Gates,Python375=371pass/4skip,54Windows custody,actionlint and offline
  strict zizmor pass.31final commands share1333identical source inputs. Diagnostic raw
  hashes/lengths/result multiplicities match. parentSHA/536/1 are SYNTHETIC LOCAL
  coordinates,not hosted authority.53prepublication runner receipts retain all failures.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2412=
  1885pass/527NotExecuted. Excluding ONLY45proven additive rows, every inherited raw
  name/outcome/error multiplicity matches535. Of300target rows,291are inside and
  9inherited endpoint rows outside the unchanged canonical filter. All46SQLLIMIT529
  healthy projection labels/hashes match. No inherited tests or exclusions changed.
- SQL memory diff is ONLY its gate/options deadline mismatch check. SQL/writer bytes,
  transactions/read policy/dependency locks/protected files remain unchanged. Replay:
  openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Finite wait is scheduler-dependent,not a hard real-time HTTP/reclamation bound.
  Already granted operations and hung provider cleanup can still hold bytes. No total
  process/fleet RSS guarantee or measured sizing claim. The denied533 postcommit
  read-reservation gap remains unfixed;14protected inherited Unit failures and
  hosted/live blockers remain. Billing cause unproven. See SQL_CONVERSATION_QUEUE_DEADLINE.md.
- Five post-status checks precede exact source-only publication. Active checkout and
  Git metadata still remain;zero-local-code/cloud-only migration is NOT achieved.
  Generated output stays classified;no source snapshots/duplicate checkouts/ZIPs/binary
  backups/user-file cleanup. Agent continues;only CRM pauses. No main/force/tags/signing/
  release/deployment/hosted rerun/credential/billing/permission/TLS/protocol changes or
  SQL/container installations. Preserve denied410/431/458/480/487/488,parked501,
  denied507 and denied533. No production acceptance claim.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round535 — bounded SQL conversation payload wait queue

- Observed 2026-09-08T12:49:54.941371+00:00; baseline a1fdc205 on the existing
  nondefault branch. Added captured MaxQueuedPayloadOperations: default64,
  zero means no waiting, maximum1024. Counts waiting operations rather than bytes.
  Reject under the existing lock, after immediate admission and before waiter or
  cancellation-registration allocation. FIFO/no-barging, cancellation reclamation,
  dispatch-slot reclamation and exactly-once lease release remain unchanged.
- SQL memory checks gate/options byte AND queue policies at construction. Mutable
  options cannot widen the captured policy. Rejection happens before SQL opens.
  Conversation GET/POST translate ONLY the distinct admission exception to static
  503 ProblemDetails with correlation ID and advisory Retry-After5. Validation,
  authorization, idempotency conflict and other persistence/cancellation semantics
  are not reclassified. No automatic retry. Writes reuse their Idempotency-Key.
-56new tests;255related (199inherited+56new) pass initial corrected, restored and
  twice in final validation. Pre-enforcement red with final fixture:22new failures/
  34controls and199inherited passes. API/config scaffolding and cancellation recheck
  exist;queue guard and route catches absent (helper dormant). Not the unmodified
  original runtime. After green, frozen-test queue-guard-only mutation reproduced
  22failures/34controls and199inherited passes. Exact source bytes restored;255green.
- New-fixture preparation failures are retained: nonexistent CreatedAt property,
  duplicate unrelated credential scopes, then malformed correlation ID exposed by
  4HTTP assertions. Only the new fixture was corrected, without weakening runtime
  validation or editing inherited tests; final-fixture pre-enforcement red reran.
- HTTP evidence uses actual local TestServer routes and real SQL conversation memory
  through a test adapter without startup initializer and a no-network SQL sentinel.
  Saturated GET/POST make zero SQL opens. This is NOT live SQL/deployed load evidence.
  Defaults64/max1024 are policy, not benchmark-derived sizing. Queue cap does not
  bound request bodies, pre-admission cloning, total process/fleet RSS, queue duration
  or hung provider cleanup. Strict FIFO may head-of-line block; no deadline added.
- Locked forced restore, Release build0warnings/errors, verify-only format pass.
  23-project direct/transitive NuGet audit:zero vulnerable rows;23locks unchanged.
  19Gates,Python375=371pass/4skip,54Windows custody,actionlint and offline strict
  zizmor pass.31final-phase commands use1330identical source inputs. Diagnostic
  raw hashes/lengths/multiplicity match; parentSHA/535/1 are SYNTHETIC LOCAL
  coordinates, not hosted provenance/acceptance. 71 prepublication runner
  receipts retain all preparation/red/mutation/full-selection nonzero outcomes.
  The first final series also failed repository text hygiene because this round's
  new documentation ended with one CR byte. Removed only that byte; kept the failed
  receipt and reran all31final-phase commands on the corrected LF-only document.
  No production/test bytes or Gate policy changed for the line-ending correction.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2367=
  1840pass/527NotExecuted. Excluding ONLY56proven additive rows, every inherited
  raw name/outcome/error multiplicity matches534 exactly. Of255target rows,
  246 are inside and 9 are outside the unchanged canonical selection;
  no filters were widened to hide this difference. All46SQLLIMIT529_HEALTHY full
  selection projection labels/hashes remain exact. No inherited test changed.
- SQL memory diff is only the gate/options queue mismatch check. All SQL/writer
  bytes, transaction/cardinality/read policies, locks and protected files unchanged.
  Replay:openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Five post-status checks precede source-only publication. One active checkout plus
  Git metadata remains; generated files stay classified. Cloud-only/zero-local-source
  migration is NOT achieved. No source copies/ZIPs/duplicate checkouts/binary backups
  or user-file cleanup. Agent continues; only CRM pauses. No main/force/tags/signing/
  release/deployment/hosted manual jobs/permission/billing/credential/TLS/protocol
  change or SQL/container/infrastructure install. Preserve denied410/431/458/480/
  487/488,parked501,denied507 and denied533. The denied533 postcommit capacity gap
  remains unfixed.14protected inherited Unit failures and hosted/live blockers remain;
  billing cause unproven. No real production acceptance is claimed.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round534 — SQL connection-open primary failure preservation

- Observed 2026-09-08T12:08:58.655232+00:00; baselinef56b3758 on the existing nondefault
  branch. The job store now delegates connection opening/failed-open cleanup to
  an internal lifecycle helper. If opening fails and DisposeAsync also fails,
  await cleanup exactly once and preserve the primary exception using bare throw.
  Preserve its instance, stack and cancellation identity; no wrapping, logging,
  retry, timer, observer callbacks or new dependency. Successful connections remain
  caller-owned; failures from their later disposal are not swallowed.
-31new controlled-provider tests;736related (705inherited+31new) pass initial,
  restored and twice in final validation. Faithful behavior-preserving extraction
  before the fix produced17new failures/14controls, with705inherited passes.
  This is executable pre-fix red after extraction, not the original unrefactored
  baseline. Frozen-after-green guard removal reproduced17new failures/14controls
  and705inherited passes. Exact production bytes were restored;736green again.
- Synchronous/asynchronous open/disposal, primary failure/timeout/cancellation,
  exact exception identity/stack, independent concurrent resources, success-path
  ownership and pending-cleanup permit retention are covered. Controlled
  DbConnection and source delegation are NOT actual SqlClient/network/SQL evidence.
  Slow/hung cleanup retains the operation and read permit; no timeout/deadline is
  introduced. Secondary failed-open cleanup errors are deliberately suppressed
  without telemetry. No general mutation-retry safety or live resource guarantee.
- Locked force restore,Release build0warnings/errors and verify-only format pass.
  23-project direct/transitive NuGet audit:zero vulnerable rows;23locks unchanged.
  19Gates,Python375=371pass/4skip,54Windows custody,actionlint and offline strict
  zizmor pass.31final-phase commands use1327identical source inputs. Diagnostic
  raw hashes/lengths/multiplicity match; parentSHA/534/1 are SYNTHETIC LOCAL
  coordinates, not hosted provenance or acceptance.40prepublication runner
  receipts retain all pre-fix/mutation/full-selection nonzero outcomes.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2311=
  1784pass/527NotExecuted. Excluding only31proven additive rows, all inherited
  raw names/outcomes/error multiplicities exactly match532. All736target rows
  are included in the unchanged canonical full selection.46SQLLIMIT529_HEALTHY
  labels/hashes remain exact. No inherited test file changed or row was renamed.
- Store diff is exactly one connection-open delegation replacement. All raw SQL,
  writer bytes, transaction/cardinality policies, eight read-admission scopes,
  payload budgets, locks, protected files and other inherited source are unchanged.
  Replay:openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Round533's independent submission-read-reservation candidate was abandoned
  after a tool-policy denial of a combined third-inherited-structural-test adjustment.
  No alternative route was attempted. Four owned tracked changes were restored
  exactly and the owned new fixture removed. No533source/commit survives; its
  formatting/test failure evidence is retained. The postcommit capacity gap
  is NOT fixed by534. A source-neutral534 comparison-helper preparation assertion
  was corrected before the comparison ran; no failed receipts were overwritten.
- Five post-status checks precede source-only publication. Keep one active checkout
  plus Git metadata; generated files remain in the classified archive. Zero-local-
  source/cloud-only migration is not achieved. No source copies/ZIPs/duplicate
  checkouts/binary backups or user-file cleanup. Agent continues; only CRM pauses.
  No main/force/tags/signing/release/deployment/hosted manual jobs/permission/
  billing/credential/TLS/protocol change or SQL/container/infrastructure install.
  Preserve denied410/431/458/480/487/488,parked501,denied507 and denied533.
  14protected inherited Unit failures and hosted/live blockers remain; billing
  cause unproven. No real production acceptance is claimed.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round532 — SQL payload-read concurrency admission

- Observed 2026-09-08T11:42:58.778491+00:00; baselinef1f17c83 on the existing
  nondefault branch. Added constructor-captured MaxConcurrentSqlPayloadReads:
  default4, positive and at most64, independently of job-worker/byte limits.
  Per-store nonblocking admission covers eight implementation scopes and ten
  public load/claim routes, including nested recent events without reacquisition.
  No waiting queue, timer, cancellation registration or observer callbacks.
- Existing argument/read-only validation precedes admission, which precedes
  connection construction/open and transaction creation. Full capacity throws
  the fixed payload-free InvalidOperationException; there is no new automatic
  retry, silent null/partial result or blanket HTTP503 contract. Mutation retry
  safety is not asserted. Exact-once disposal retains permits through provider
  resource disposal, including body/cancellation/disposal failures.
-65new local cases pass;705related (640 inherited+65new) passed initial,
  restored and twice in final validation. Frozen after initial green, bypassing
  all eight actual store admission scopes caused26new failures/39controls;
  all640 inherited cases still passed. Restoring exact production bytes restored
  all705passes. This is post-implementation mutation evidence, not executable
  pre-implementation red. No inherited tests were edited.
- Public-route tests use an invalid SqlClient connection keyword sentinel that
  fails locally before DNS/socket/SQL I/O, including in mutation. Controlled
  async-disposal and source-wiring checks are supplementary, not live SQL/provider
  evidence. Initial fixture build used an incorrect startup method name; only the
  new fixture was corrected to existing LoadStartupAsync. Verify-only formatting
  found new initializer-layout/final-line-ending issues, corrected before freeze.
  All failures remain recorded rather than rewritten as successful runs.
- Locked force restore,Release build0warnings/errors and verify-only format
  passed.23-project direct/transitive NuGet vulnerability audit:zero vulnerable
  rows;all23locks unchanged.19Gates,Python375=371pass/4skip,54Windows custody,
  actionlint and offline strict zizmor passed on1325stable source inputs across
  31final commands. Diagnostic raw hashes/lengths/multiplicity match; parentSHA/
  532/1coordinates are SYNTHETIC LOCAL, not hosted provenance or acceptance.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2280=
  1753pass/527NotExecuted. Excluding only65proven additive rows, inherited raw
  names/outcomes/error multiplicities exactly match531. All705target cases are
  in the unchanged canonical full selection.46inherited SQLLIMIT529_HEALTHY
  labels/hashes are identical.14protected inherited Unit failures remain.
- All raw SQL strings, writer bytes, transaction/cardinality policies, inherited
  source/tests outside the reviewed diff,23locks and protected hashes are unchanged.
  Replay stays openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.
- Capacity is per store instance, not fleet-wide/RSS/object-retention or a limit
  on all SQL commands. Returned snapshots can outlive permits. Slow/hung provider
  disposal retains capacity; no drain/completion-time bound is added. Defaults
  are unmeasured workload policy. Sizing, worker/read fairness and priority,
  HTTP-specific overload behavior, real SqlClient cancellation/draining/rollback
  and live production acceptance remain pending.
- Five post-status checks must complete before source-only publication. No source
  snapshots, duplicate checkouts, binary/ZIP backups or user-file cleanup. Keep
  one active checkout plus Git metadata; generated evidence stays under the
  existing classified archive. Agent continues; only CRM integration is paused.
  No main merge,force,tags,signing,release,deployment,hosted dispatch/rerun/cancel,
  permission/billing/credential/TLS change or SQL/container/infrastructure install.
  Denied410/431/458/480/487/488, parked501 Replay privacy and denied507 Developer
  search remain unchanged. Hosted/live blockers remain; billing cause unproven.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round531 — aggregate SQL load payload budget

- Observed 2026-09-08T11:19:21.539777+00:00; baseline87e86f52 on the existing
  nondefault branch. Added captured MaxReadPayloadUtf8Bytes:64,000,000 default,
  positive and at most256,000,000. Per-value writer/read envelopes remain unchanged.
  One operation-owned budget spans both snapshot queries, a job plus its recent
  events, each event page/full-event read, and each claimed job plus recent events.
  All three lease readers use the smaller job/read cap before payload accumulation.
- Charge strict UTF8 wire bytes, including whitespace, escaping and extension
  data. Streaming reads use the smaller remaining/per-value limit. No per-row or
  cross-query budget reset, partial result, row skipping, automatic truncation,
  SQL TOP, raw SQL/schema/procedure or transaction/cardinality-policy change.
  A failed/partially consumed budget is not reusable; new operations are independent.
  The common event loop checks cancellation before/after row reads and at EOF;
  text-reader disposal and outer reader/command/transaction ownership are retained.
-41new local cases pass;640related (599 inherited+41new) passed initial,
  restored and twice in final validation. Frozen after initial green, a deliberate
  bypass of the actual SQL payload-reader budget caused9new failures/32controls;
  all599inherited cases still passed. Restoring exact production bytes restored
  all640passes. This is post-implementation mutation evidence, not an executable
  pre-implementation red. No inherited test files were changed.
- Initial fixture build failed on xUnit2013; the new assertion was corrected to
  Assert.Single. Verify-only format found new initializer/final-newline and one
  inserted line-ending defect; only those formatting issues were corrected before
  freezing. All failed commands remain recorded, not rewritten as successful runs.
- Locked force restore,Release build0warnings/errors and verify-only formatting
  passed.23-project direct/transitive NuGet vulnerability audit:zero vulnerable
  rows;all23locks unchanged.19Gates,Python375=371pass/4skip,54Windows custody,
  actionlint and offline strict zizmor passed on1323stable source inputs across
  31final commands. Diagnostic raw hashes/lengths/multiplicity match; parentSHA/
  531/1coordinates are SYNTHETIC LOCAL, not hosted provenance or acceptance.
- Full Unit6840=6821pass/14fail/5NotExecuted; selected Integration2215=
  1688pass/527NotExecuted. Excluding only41proven additive rows, inherited raw
  names/outcomes/error multiplicities exactly equal530. All640target rows are in
  the unchanged canonical full selection.46healthy legacy wire-projection labels
  and hashes remain exact. Protected source and immutable Replay remain unchanged.
- This caps aggregate wire admission, not object-graph/RSS/concurrent-work/CPU,
  serializer single-token scratch, provider disposal/draining/cancellation/rollback
  or network acceptance. Live aggregate-size inventory is required: individually
  legal rows may exceed the operation budget and cause startup/lease/export loads
  to fail closed. No live inventory,SQL repair,migration,rollback or rollout was
  performed. Streaming export and full resource acceptance remain unfinished.
- Source history remains GitHub-only with one active checkout+Git metadata; no
  new source snapshots/ZIPs/duplicate checkouts/binary backups or user-file cleanup.
  No main/force/tags/signing/release/deployment/hosted manual jobs/CRM-user SQL or
  account/billing/credential/TLS/protocol workarounds. Preserve denied410/431/458/
  480/487/488,parked501,denied507. Agent continues;only CRM integration paused.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round530 — sequential SQL payload reader contract

- Observed 2026-09-08T10:51:27.873637+00:00; source baseline2fa043c6 on the existing
  nondefault branch. All eight payload-returning SQL command sites now use one
  helper with exactly SequentialAccess and the original cancellation token.
  Snapshot/job/event loads and three lease claims are covered; no Default
  fallback, SingleRow/SingleResult/CloseConnection flags or nonpayload reader
  behavior changes. This supplies a documented provider streaming prerequisite,
  not measured live SqlClient/network/RSS acceptance.
- Fixed backward column access: the lease response no longer pre-scans nulls
  through ordinal10 then returns to0. Each required/null/value read consumes
  its column before moving on. Owner and both idempotency helpers cache each
  nullable scalar in order. Payload TextReaders dispose before later columns,
  rows or result sets; caller reader/command/transaction ownership is unchanged.
  Existing strict byte caps, serializer bytes, row authority, owner/hash/status/
  fencing/lineage/cardinality admission and Replay remain unchanged. All raw SQL
  strings, schema, procedures and transaction policy are byte unchanged.
- Frozen pre-implementation reader-contract tests:38, with27 expected red
  access/disposal failures and11 healthy controls; all528 inherited related
  cases passed during red. After the fix,599 related cases passed twice:
  71 new (38 frozen plus33 supplemental),528 inherited. Every target row is
  inside the unchanged canonical full selection. The frozen file did not
  change after red;46 inherited healthy projection labels/hashes remain exact.
- Initial supplemental fixture build failed on Component.Disposed name hiding
  and the xUnit Func<Task> assertion overload. Only that new fixture was fixed
  before its first green freeze; the failed build is retained. One inherited
  source assertion was explicitly strengthened from Default to the tested
  helper and exact SequentialAccess, retaining all transaction/cardinality
  assertions. All other inherited test/source bytes are unchanged.
- Strict locked force restore, Release build and verify-only formatting passed;
  build0 warnings/errors.23-project NuGet direct/transitive vulnerability audit
  returned no vulnerable rows;23 lockfiles unchanged. Unit6840=6821 passed,
  14 failed,5 NotExecuted. Selected Integration2174=1647 passed,527 NotExecuted.
  Removing only71 separately verified additive rows leaves every inherited
  raw test name/outcome/error multiplicity identical to529. No exclusions,
  renames, suppressed failures or full-suite acceptance.
-19 Gates, actionlint/offline strict zizmor passed. Python375=371 passed and
  4 skipped; Windows local custody54 passed. 1321 source inputs matched
  across31 final commands. Diagnostic raw hashes/lengths/result multiplicities
  matched; parentSHA/530/1 coordinates are SYNTHETIC LOCAL, not hosted provenance.
- Dedicated live SQL streaming, connection reuse, rollback and cancellation
  acceptance remain pending. Provider disposal/draining is not an end-to-end
  I/O/time budget; single-token allocations, aggregate export/event batches,
  concurrency and RSS remain open. Multiply-invalid rows may report an earlier
  ordinal defect rather than a later pre-scanned null; invalid data is never
  skipped or normalized. See [SQL payload limits](SQL_JOB_PAYLOAD_LIMITS.md).
  No main merge, force, tag, signing, release, deployment, hosted manual run,
  account/billing/permission or TLS/credential workaround. Only CRM integration
  is paused. No source snapshot, duplicate checkout or user-file cleanup.

**repository/local contract NOT passed; live production acceptance pending**

## Earlier local verification: round529 — SQL job/event payload byte admission

- Observed 2026-09-08T10:26:12.318343+00:00; source baseline97a37220 on the existing nondefault branch.
  Added constructor-captured job/event UTF-8 byte limits (defaults8,000,000 and
  1,000,000; hard maxima32,000,000 and8,000,000). Invalid configuration rejects
  construction; later caller option mutation cannot change active admission.
  All job/event and three lease-claim reads use a bounded application TextReader
  accumulator; direct restore checks precede JsonDocument parsing. All four SQL
  serialization sites use a capped output stream. Exact accepted legacy indented
  writer bytes remain unchanged. Strict stateful encoding handles split Unicode,
  rejects malformed UTF-16, honors cancellation and clears pooled scratch.
- Existing fail-closed duplicate/control-state/lineage validation, row authority,
  shared serializer options, SQL/schema/procedure/transaction policy and Replay
  are unchanged. Restore errors stay sanitized; lease protocol retains its
  InvalidDataException. No payload is truncated, skipped or normalized. See
  [SQL job payload limits](SQL_JOB_PAYLOAD_LIMITS.md) for rollout and recovery.
- This is per-value wire-byte admission, NOT a full SQL memory-budget solution.
  No SequentialAccess change: SqlClient can still buffer LOBs. Single-token
  serializer scratch, final strings/object graphs, all-job exports, event batches,
  concurrency and RSS are not bounded. No live SQL performed. Historical rows
  require approved inventory, compatible configuration and explicit repair;
  defaults are not measured compatibility/capacity acceptance for a real database.
- Frozen existing-entry-point suite:34 cases, corrected red21 missing-limit
  failures/13healthy passes;438 inherited related passes. Initial red24 failures
  included3 wrong compact-writer fixture expectations. Only independent writer
  byte expectations were corrected to existing WriteIndented=true before
  refreezing; no production or inherited test changed through corrected red.
  Supplemental tests initially produced55rows/4failures: discovery normalized
  malformed UTF-16 and collapsed a high/low identity, while one lease expectation
  used the wrong exception type. ASCII labels now construct/independently verify
  four malformed strings at runtime; the test expects existing InvalidDataException.
  Supplemental56 tests froze after these corrections, not before implementation.
  No production relaxation or inherited test edits. All failed attempts retained.
- Final90new=34frozen+56supplemental and528related pass twice. All33 common red
  healthy projection labels/hashes remain exact; final46 projections include13
  new recovery checks and match repeat. All438 inherited target raw names/outcomes/
  error multiplicities exactly match corrected red. All528 target cases appear
  in the unchanged canonical full selection, with no extra counting of repeats.
- Unit6840=6821passed/14failed/5skipped; selected Integration2103=1576passed/
  527skipped. Subtract only90 separately verified additive rows: every inherited
  raw name/outcome/error multiplicity exactly matches528. No exclusions, renaming
  or comparison exceptions. Full suite STILL FAILS; SQL skips are not acceptance.
- Strict locked/forced restore, Release build, verify-only format,19Gates,
  actionlint/offline strict zizmor pass. NuGet direct/transitive audit23projects:
  zero vulnerable rows;23unchanged locks. Python375=371passed/4skipped and local
  custody54passed. All1319 source inputs match across31 final-phase commands.
  The42 pre-status command records retain initial/corrected red, failed initial
  supplemental target and the known full-suite failure as the only nonzero exits.
  Diagnostic v1 raw hashes/lengths/result multiplicities match; parentSHA/529/1
  remain SYNTHETIC LOCAL, not hosted provenance. Source-review helper corrected
  an original-blank-line reconstruction assumption; read-only inspection errors
  were retained without source changes. Status is the sole post-validation source
  edit; five post-status checks are required before publication.
- Protected hashes, denied410/431/458/480/487/488, parked501 Replay privacy and
  denied507 Developer search are preserved.14inherited Unit failures, hosted505
  SQL OS31/schema/permission/cleanup/collation and hosted506 account-start blockers
  remain. Billing cause is not established. No hosted dispatch/rerun/cancel, main
  change, force/tags/signing/release/deployment, CRM/user SQL, installation,
  account/permission/billing or TLS/credential/protocol workaround. Only CRM
  integration is paused; Agent goal remains active/incomplete. One active checkout;
  generated evidence stays classified in the existing archive, without source
  snapshots, ZIPs, duplicate checkouts, binary backups or user-file cleanup.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round528 — SQL execution-state restore admission

- Observed 2026-09-08T09:51:17.514526+00:00; source baseline110d67d9 on the existing nondefault branch.
  Three exact insertions (27 added production lines) in SqlServerAgentJobStore:
  validate the finite enum domains of job RunStatus, Request.ApprovalMode,
  optional WaitState.Kind, optional Result.Status, optional approval
  IntegrationMode/DecisionPhase, and event Progress.Status. Unknown numeric and
  quoted-numeric control codes fail through the existing sanitized JSON boundary.
  Shared writer/options, SQL/schema/procedures, enum definitions, row authority,
  immutable lineage and duplicate JSON admission remain unchanged.
- No blanket required-member, cross-field lifecycle or global nested enum policy.
  Every defined member across these fields remains accepted as name, lowercase
  name, integer and quoted integer. Null/omitted optional state and nullable
  phase, defined defaults and ignored future extensions remain compatible.
  Structured SQL Status/identity/owner/cancellation/next-attempt still override
  their payload projections; even an undefined overridden payload job Status is
  accepted. Invalid persisted control states require investigation/repair, not
  automatic normalization. Reader rollout must precede future enum writers.
- Frozen executable red:269 new=58failed/211healthy passed; all75 inherited SQL
  payload admission cases passed. Every58failure accepted an unknown numeric code,
  with fixture decoding and healthy recovery projections already successful.
  No executable fixture correction or post-freeze test edit. A receipt verifier
  initially double-counted58 duplicated TRX failure-summary output records; it
  now inspects per-result StdOut only. A native-shell continuation also launched
  four premature final commands against unchanged production; the failed target
  exactly matched red. All attempts retained; no premature green claim. Fresh
  unique retry1 labels provide the actual implementation verification.
- Final269new and344related pass twice. All262 per-result healthy/recovery
  projection labels/hashes exactly match red/final/repeat. All75 inherited raw
  red/final/repeat names/outcomes/errors match. All269new and344related are in
  the unchanged canonical full selection; repeated runs are not unique tests.
- Unit6840=6821passed/14failed/5skipped; selected Integration2013=1486passed/
  527skipped. After subtracting only the269 separately verified additive rows,
  every inherited raw name/outcome/error multiplicity exactly matches527.
  No result renaming/exclusion or comparison exception. Full suite STILL FAILS;
  SQL skips are not live acceptance.
- Strict locked/forced restore, Release build, verify-only format,19Gates,
  actionlint/offline strict zizmor pass. NuGet direct/transitive audit23projects:
  zero vulnerable rows;23unchanged locks. Python375=371passed/4skipped and local
  custody54passed. All1315 source inputs match across31actual final-phase
  commands.39pre-status records include the retained premature attempts; the
  only nonzero records are red, premature baseline target and known full-suite
  failure. Diagnostic v1 raw hashes/lengths/result multiplicities match;
  parentSHA/528/1 are explicitly SYNTHETIC LOCAL, not hosted provenance. Status
  is the sole post-validation source edit; five post-status checks are required
  before publication. Protected hashes and Replay tuple are unchanged.
- See SQL_EXECUTION_STATE_ADMISSION.md. Two pinned official .NET v10.0.0
  explanatory sources were retrieved with normal TLS/HTTP200; not an attestation
  of the installed runtime. Real existing private SQL restore entry points were
  exercised on read-only stores without opening SQL or initializing file storage.
  No privilege-bypass proof, new payload byte/allocation budget, file-provider
  change, authenticated-storage, transaction/concurrency or live acceptance
  claim. SQL job/event payload memory bounds remain a separate unfinished gap.

No user-file operations, source snapshots/ZIPs/duplicate checkout, SQL/CRM access,
infrastructure installation, manual hosted action/inspection, account/billing/
credential/TLS/protocol workaround, main merge, force/tags/signing/release/deploy.
One active checkout plus Git metadata, version history on user GitHub, generated
evidence classified in the existing archive.14 inherited local failures,
hosted SQL/schema/permission/account startup blockers and all actual
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round527 — SQL conversation payload admission

- Observed 2026-09-08T09:19:59.760377+00:00; source baseline fe1a8472 on the existing nondefault branch.
  Three exact substitutions in SqlServerConversationMemory: a private copied
  read-deserializer option forbids repeated mapped properties; persisted reads
  use that option; JSON rejection retains the existing identity-only exception
  message without attaching the private parser exception. Shared writer codec,
  writer bytes, SQL/schema, relational key and exact timestamp checks, streaming
  limits, clear-on-return rentals, six-times reservations and FIFO remain unchanged.
- Scope is mapped properties, including decoded escapes and case aliases, not a
  new blanket schema policy. Ignored future extensions, including duplicate
  ignored names and nested values, remain ignored and are explicitly tested.
  Singular aliases, quoted sequence, null recipient, Unicode and escaped content
  remain compatible. No extra DOM materialization, new total-memory bound,
  authenticated-storage or global server/SQL/telemetry log-privacy claim.
- Executable red: 89 new = 58 failed / 31 healthy passed; all 70 inherited payload
  limit/snapshot cases passed. Construction, reader disposal and released capacity
  were checked before new admission assertions. The 54 duplicate-property cases
  were accepted by unchanged production; four parser exceptions were retained,
  two exposing the private canary path. Strict restore, build and verify-only
  format passed before freeze. No executable fixture corrections or post-freeze
  test edits. All 89 new now pass; all 159 related pass twice, with exact raw
  names/outcomes/errors across final/repeat and all 70 inherited red/final/repeat
  rows. IO/cancellation exception identity, reader disposal and relational
  metadata mismatch rejection remain covered through the existing streaming seam.
- Full Unit 6840 = 6821 passed / 14 failed / 5 skipped; selected Integration
  1744 = 1217 passed / 527 skipped. The unchanged canonical selection includes
  all 89 new cases and all 159 related cases: repeated target runs are not extra
  unique tests. Removing only the separately verified additive 89 cases, every
  inherited raw name/outcome/error multiplicity exactly matches round526.
  No inherited results renamed, excluded or double-counted; no comparison
  exception. The full suite STILL FAILS; skipped SQL is not acceptance.
- Strict locked/forced restore, Release build, verify-only format, 19 Gates,
  actionlint/offline strict zizmor passed. NuGet direct/transitive audit:
  23 projects, zero vulnerable rows, 23 byte-unchanged lockfiles. Python 375 =
  371 passed / 4 skipped; Windows-local custody 54 passed. All 1313 source inputs
  match across 31 final-phase commands. Of 35 pre-status runner records, only
  executable red and the inherited failing full suite are nonzero. Diagnostic v1
  raw hashes/lengths/result multiplicities match; parentSHA/527/1 are explicitly
  synthetic LOCAL coordinates, not hosted provenance. Status is the only
  post-validation source edit; five post-status checks recorded separately before
  source publication. Protected files and the Replay tuple remain byte-unchanged.
- See SQL_CONVERSATION_PAYLOAD_ADMISSION.md. Pinned official .NET Runtime v10.0.0
  explanatory sources were retrieved using normal TLS (HTTP200), not treated as
  exact installed-runtime attestation. Executable tests exercise the existing
  production streaming/encoding/budget/deserialization seam using in-memory
  records, with SQL connection access asserted absent. This is not live SQL,
  cross-process persistence or load acceptance.

No user-file/source-snapshot operation, SQL/CRM connection, infrastructure install,
manual hosted action/inspection, account/credential/TLS/protocol workaround,
main merge, force/tags/signing/release/deployment. One active checkout plus Git
metadata, source history on GitHub and classified generated evidence. The 14
inherited local failures, hosted SQL/schema/permission/account startup blockers
and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round526 — malformed request-body HTTP error boundary

- Observed 2026-09-08T08:51:33.687994+00:00; source baseline8ae0e51 on the existing nondefault branch.
  RequestBodyLimitMiddleware now classifies only a pre-read BadHttpRequestException
  with status400 as a fixed sanitized400 ProblemDetails, not an unhandled500.
  The pre-read completion marker prevents claiming downstream endpoint exceptions.
  Existing body/server limits,413/408/415 behavior, original-stream ownership,
  correlation/security headers and four-reason application metric allowlist remain.
  No new metric reason/callback, protocol policy or Replay change is introduced.
- Executable red:20new=6failed/14healthy passed. Three actual local Kestrel HTTP/1.1
  malformed chunk-size/terminator/trailer cases returned500; three direct pre-read
  faults escaped. Construction/custody assertions passed first; malformed messages
  were absent and subsequent healthy requests succeeded in every wire case.
  Initial build passed; verify-only formatter reported one EOF CRLF, manually
  corrected before executable freeze. That failed command is retained. Frozen
  build/format passed on unchanged production before red; no post-freeze test edits.
  All20new now pass;137related pass twice, including14unchanged healthy controls.
  Of117inherited rows,116raw names/outcomes/errors match red/final/repeat exactly;
  one existing CorrelationId MemberData case generates a new Guid each discovery.
  The initial comparison correctly failed on that raw-name difference and is
  retained. All three raw random-case rows are retained separately, each Passed
  with no error, unchanged source/method identity; no test/result renaming or
  exclusion.136of137final/repeat raw rows match exactly. No claim that all117raw
  inherited names matched. Memory/spill cleanup, full-rental
  zeroing after a throwing read, stream restoration, started-response rethrow,
  unknown/cancellation/downstream exception identity and healthy rewind are covered.
- Full Unit6840=6821passed/14failed/5skipped; selected Integration1655=
  1128passed/527skipped. Every inherited raw name/outcome/error multiplicity exactly
  matches525. New20are outside the unchanged canonical local full selection;
  of137related target rows,0are already inside and137are separate.
  No exclusion/renamed failures/double counting. The full suite STILL FAILS;
  skipped SQL is not acceptance. Production CI already runs unfiltered full tests;
  no workflow-selection edit. Strict locked/forced restore, Release build,
  verify-only format,19Gates, actionlint/offline strict zizmor passed. NuGet direct/
  transitive audit:23projects/zero vulnerable rows/23unchanged locks. Python375=
  371passed/4skipped; Windows-local custody54passed.1311source inputs match across
  31final-phase commands. Diagnostic v1 raw hashes/lengths/result multiplicities
  match; parentSHA/526/1are explicitly synthetic LOCAL coordinates, not hosted
  provenance. Status is the only post-validation source edit; five post-status
  checks recorded separately before source publication.
- See MALFORMED_REQUEST_BODY_BOUNDARY.md. Pinned ASP.NET Core v10.0.0 explanatory
  source retrieved via normal TLS(HTTP200); web tool returned no usable content.
  Actual locally installed runtime/wire behavior proves the defect. No claim of
  prior authorization bypass, request smuggling, global server-log privacy,
  response after client disconnect, or HTTP2/3/IIS/proxy/live deployment acceptance.

No user-file/source-snapshot operation, SQL/CRM connection, infrastructure install,
manual hosted action/inspection, account/credential/TLS/protocol workaround,
main merge, force/tags/signing/release/deployment. One active checkout plus Git
metadata, source history on GitHub and classified generated evidence.14inherited
local failures, hosted SQL/schema/permission/account startup blockers and real
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round525 — file-job snapshot recovery admission

- Observed 2026-09-08T08:31:13.220644+00:00; source baselined8bb656 on the existing nondefault branch.
  FileAgentJobStore now uses restore-only duplicate-property admission: document
  preflight covers decoded ordinal duplicate names even inside ignored extension
  objects/array members, and typed restoration rejects mapped casing aliases.
  JSON errors retain the existing filename-only failure message/error log without
  attaching parser exceptions that may expose persisted private property names.
  Shared writer options/bytes/temporary-file replacement, SQL code, effective
  depth64, existing topology/idempotency checks and Replay tuple are unchanged.
- Actual synthetic temporary-file red:65new=51failed/14healthy passed, with118
  inherited related cases passed.45failures admitted ambiguous JSON and6retained
  parser exceptions; a synthetic private name appeared in one parser path.
  All construction assertions passed. Before freezing, an initial compilation
  typo used creation ExactReplay instead of existing Replayed; verify-only format
  then found2nested-foreach indentations and1EOF line ending. These were manually
  corrected and both original command failures retained. Frozen build/format
  passed, then executable red ran against unchanged production. No test changes
  occurred after that freeze. All65new now pass; the183related cases pass twice,
  including118inherited raw results identical to red and13healthy projection
  hashes unchanged across red/final/repeat. Tests cover load/startup/job/events,
  save/create/capacity/replay/decision rejection, unchanged files/no candidate or
  tmp writes, semaphore recovery after repair, legacy reads and exact writer bytes.
- Full Unit6840=6821passed/14failed/5skipped; selected Integration1655=
  1128passed/527skipped. Every inherited raw name/outcome/error multiplicity
  exactly matches524with no exclusion or renamed failure. The65new cases are
  outside the unchanged canonical full selection. Of183related target rows,
  75are already inside that selection and108are separate; no double count.
  The full suite STILL FAILS; skipped SQL is not acceptance. Strict locked/forced
  restore, Release build, verify-only format,19Gates, actionlint and offline strict
  zizmor passed. NuGet direct/transitive audit:23projects, zero vulnerable rows,
  all23lockfiles unchanged. Python375=371passed/4skipped; Windows-local custody
  54passed.1309source inputs match across31final-phase commands. Diagnostic v1
  raw hashes/lengths/result multiplicities match; parentSHA/525/1are explicitly
  synthetic LOCAL coordinates, not hosted provenance. Status is the only
  post-validation source change; five post-status checks recorded separately.
- See FILE_JOB_SNAPSHOT_ADMISSION.md. Pinned dotnet/runtime v10.0.0 primary source
  retrieved via normal TLS (HTTP200); web tool returned no usable text. Actual
  local executable behavior establishes the defect. Document preflight adds a
  temporary DOM; no new byte/allocation bound, authenticated storage, broad
  nullability/schema policy, cross-process lock, crash-durability or established
  remote compromise is claimed. Invalid snapshots need operator repair, not an
  automatic rewrite. Existing IO/unauthorized/unsupported error handling remains.

No user-file/source-snapshot operation, SQL/CRM connection, infrastructure
installation, hosted inspection/manual workflow action, account/credential/TLS/
protocol workaround, main merge, force/tags/signing/release or deployment. One
active checkout plus Git metadata, classified generated evidence and source
history on GitHub.14local failures, hosted SQL/schema/permission/account blockers
and actual GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain open.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round524 — source-binding verifier policy lifetime

- Observed 2026-09-08T08:09:03.729056+00:00; source baseline4aa484a on the existing nondefault branch.
  SourceIdentityBindingVerifier now captures the required-signature flag and
  header name at construction alongside its already-owned encoded key ring.
  Mutation of the original options cannot disable that enabled verifier or
  redirect its accepted signature header. HMAC domain/version/payload bytes,
  Unicode normalization, key encoding/trimming/deduplication, signature parsing,
  constant-time comparison and Production startup validation remain unchanged.
  Explicit unsigned development instances retain their construction policy.
- This is a reproduced in-process policy-lifetime defect, not an established
  external mutation route or remote compromise. Policy/header/key changes need
  a coherently configured new verifier/host restart. No hot reload, atomic
  concurrent options capture, global source-lock policy snapshot, key zeroization
  or coordinated live key-rotation acceptance is claimed.
- Executable red:32new cases=14passed/18failed, including8actual HTTP failures.
  Final32passed, including14actual TestServer HTTP cases through actual auth,
  model binding/controllers and the DI singleton verifier. Existing downstream
  missing-idempotency/disabled-sync-run rejections prove post-binding reachability
  without authorizing any actual job/run. Fail-fast storage verifies zero job
  reads/writes. All14red controls remain passed. Related377passed twice:
  the new32,99inherited HTTP rows exactly matching523and246key-encoding
  controls. The fixture built on its first attempt. Verify-only format then
  reported2anonymous-object whitespace separators; only those spaces became
  line breaks/indentation. Inverse substitutions reconstruct the frozen red hash;
  no case, assertion, value or executable token changed. Initial formatter exit2
  and all original red evidence are retained, not overwritten.
- Full Unit6840=6821passed/14failed/5skipped; selected Integration1655=
  1128passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches523exactly. The377related target rows are outside that unchanged
  canonical selection and recorded separately, not added to full-suite counts.
  The full suite STILL FAILS; skipped SQL is not acceptance.
  Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed after the disclosed
  whitespace correction. NuGet direct/transitive audit:23projects, zero vulnerable
  rows, all23lockfiles byte unchanged. Python375=371passed/4skipped;
  Windows-local custody54passed. All1307source inputs match across31final-phase
  commands. Diagnostic exporter v1is unchanged; raw TRX hashes/lengths/result
  multiplicities match. parentSHA/524/1are synthetic LOCAL coordinates, not
  hosted provenance. Status is the sole post-validation source change; five
  post-status checks are recorded separately.
- See SOURCE_BINDING_POLICY_SNAPSHOT.md. Microsoft options guidance was retrieved
  using normal HTTPS verification (HTTP200); the web tool supplied no usable text.
  Actual code and executable tests establish the defect, not a reference assertion.

No SQL/CRM connection, user-file operation, infrastructure installation, hosted
inspection/manual workflow action, account/credential/TLS/protocol workaround,
main merge, force/tags/signing/release or deployment. One active checkout plus
Git metadata and classified generated outputs; source history on GitHub without
source snapshots, ZIPs or duplicate checkouts. All14local failures, hosted SQL/
schema/permission/account blockers and real Docker/GitHub/Azure/Kubernetes/SQL/
OIDC/Sigstore/GHCR acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round523 — job-control HTTP error boundary

- Observed 2026-09-08T07:32:25.980438+00:00; source baseline0f1e916 on the existing nondefault branch.
  Approve/reject/retry no longer copy unclassified InvalidOperationException
  messages into public ProblemDetails. Only these three catches use one fixed,
  bounded detail; existing409/title/correlation and explicit typed errors remain.
  No approval, ownership, idempotency, durable persistence, retry algorithm,
  logging, schema or Replay behavior is changed. This does not reclassify backend
  failures or claim that409is the correct status for all infrastructure failures.
- Executable red:36new actual TestServer HTTP cases=24passed/12failed. All12
  sync/async durable-read fault cases exposed the synthetic provider message
  before the fix, across3actions and both idempotency modes. All24explicit
  authentication/scope/key/not-found/typed-error controls passed. Final36passed;
  related99passed twice, including63inherited cases. Tests verify
  fixed detail/sub1KiB body, no false replay header, single read and zero writes.
  Two initial new-fixture compiler failures were retained and corrected before
  behavior red; the behavior-frozen file stayed byte identical thereafter.
- Full Unit6840=6821passed/14failed/5skipped; selected Integration1655=
  1128passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches522exactly. The99related HTTP cases are outside that unchanged full
  selection and are recorded separately, not counted as additional full rows.
  The full suite STILL FAILS; skipped SQL is not acceptance.
  Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed. NuGet direct/transitive
  audit:23projects, zero vulnerable rows, all23lockfiles byte unchanged.
  Python375=371passed/4skipped; Windows-local custody54passed. All1305source
  inputs match across31final-phase commands. Diagnostic exporter v1is unchanged;
  raw TRX hashes/lengths/result multiplicities match. parentSHA/523/1are
  synthetic LOCAL coordinates, not hosted provenance. Status is the sole
  post-validation source change; five post-status checks are recorded separately.
- This is a tested HTTP confidentiality boundary with an injected durable store,
  not a real-secret incident, production SQL/Kestrel/TLS/hosted acceptance, or a
  repository-wide diagnostic audit. Stored result/event errors and internal
  diagnostics are outside scope. See JOB_CONTROL_ERROR_BOUNDARY.md.
  Official Microsoft error-handling guidance was retrieved using default HTTPS
  verification (HTTP200); the web tool supplied no usable text. Actual local
  code/tests establish the defect, not a reference assertion.

No SQL/CRM connection, user-file operation, infrastructure installation, hosted
inspection/manual workflow action, account/credential/TLS/protocol workaround,
main merge, force/tags/signing/release or deployment. One active checkout plus
Git metadata and classified generated outputs; source history on GitHub without
source snapshots, ZIPs or duplicate checkouts. All14local failures, hosted SQL/
schema/permission/account blockers and real Docker/GitHub/Azure/Kubernetes/SQL/
OIDC/Sigstore/GHCR acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round522 — conversation payload envelope snapshot

- Observed 2026-09-08T07:09:14.155498+00:00; source baselineb9cfcad on the existing nondefault branch.
  SQL conversation store reservations, codec checks and per-operation read
  budgets now share one owned immutable constructor-captured numeric envelope.
  Capture validates its own values with existing option validation before gate
  capacity comparison. Standalone codec/read-budget consumers also snapshot.
  No original mutable options object is consulted during active operations.
- Executable red reproduced a queued escaped write reaching the injected SQL
  connection boundary after source options widened its effective payload limit.
  This is in-process configuration drift, not demonstrated remote access or an
  observed production incident; no existing automatic options-mutator was found.
  Applying new limits requires a coherently constructed replacement store/gate.
  Capture is not an atomic concurrent reload transaction or a measured heap cap.
- 48additive tests: unchanged production22passed/26failed, with15explicit
  unchanged-options/read-budget controls passing. Frozen tests remained byte
  identical through implementation and all validation; no fixture correction,
  formatter write mode or inherited test changes. Final48passed; related113=
  78passed/35skipped twice, including65inherited cases. All15healthy projections
  match red, both targets and full execution, including writer/readback bytes.
  Deterministic exact/one-byte reservation, cancellation and full permit
  recovery checks use an unopened injected SQL boundary and in-memory records.
- Full Unit6840=6821passed/14failed/5skipped; selected Integration1655=
  1128passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches521exactly. The full suite STILL FAILS; skipped SQL is not acceptance.
  Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed. NuGet direct/transitive
  audit:23projects, zero vulnerable rows, all23lockfiles byte unchanged.
  Python375=371passed/4skipped; Windows-local custody54passed. All1303source
  inputs match across31final-phase commands. Diagnostic exporter v1 is unchanged;
  raw TRX hashes/lengths/result multiplicities match. parentSHA/522/1 are
  synthetic LOCAL coordinates, not hosted provenance. Status is the sole
  post-validation source change; five post-status checks are recorded separately.
- Existing startup validation, limits, reservation multiplier, writer JSON/bytes,
  SQL schema/queries, row identity, ownership/idempotency, deadlock retry, Replay
  and protected contracts are unchanged. Scope and limitations are documented
  in SQL_CONVERSATION_PAYLOAD_SNAPSHOT.md. Microsoft Learn options guidance was
  retrieved over default-validated TLS (HTTP200); the web tool supplied no usable
  text. Executable local source/tests, not the reference, establish this defect.

No SQL/CRM connection, user-file operation, infrastructure installation, hosted
inspection/manual workflow action, account/credential/TLS/protocol workaround,
main merge, force/tags/signing/release or deployment. One active checkout and
classified generated outputs; source history on GitHub without source snapshots,
ZIPs or duplicate checkouts. All14local failures, hosted SQL/schema/permission/
account blockers and real Docker/GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round521 — SQL payload ambiguity admission

- Observed 2026-09-08T06:47:18.499074+00:00; source baseline50b832c on the existing nondefault branch.
  Actual SQL job/event restore entry points now reject duplicate decoded JSON
  names, including ignored extension objects and objects nested in arrays.
  Restore-only typed options reject duplicate mapped casing aliases without
  rejecting a single alias or distinct unknown `alpha`/`ALPHA` dictionary keys.
  No writer options/bytes, SQL schema/procedures or Replay identity change.
- Null roots, malformed shapes, null job Request and null event Progress fail
  closed with deterministic structured-ID diagnostics. Parser exceptions and
  payload contents are not attached to logs, inner exceptions or error Data.
  Existing structured owner/status/cancellation/next-attempt and event ID/sequence
  authority, immutable retry lineage, optional members/extensions, nullable
  optionals, quoted-number and enum compatibility remain unchanged.
- 75additive tests exercise the actual private restore methods via test-only
  delegates on a real read-only store, without opening SQL or initializing the
  legacy file store. Six initial event fixture splices were ineffective due to
  JSON timestamp-string re-encoding; all initial failures are retained, not
  misclassified as34valid reproductions. Corrected normalization plus explicit
  source-match/nonidentity assertions were frozen, then production was restored
  to its exact parent bytes for fresh executable red:41healthy passed/34valid
  rejection contracts failed. No test assertions were weakened. The original
  production fix was reapplied byte-for-byte; all75now pass.
- Combined target325=246passed/79skipped twice, including250inherited tests.
  All41healthy projection hashes match initial red, corrected red, both targets
  and full execution. No inherited test file changed. Full Unit6840=
  6821passed/14failed/5skipped; selected Integration1607=1080passed/527skipped.
  Every inherited raw name/outcome/error multiplicity matches520exactly.
  The full suite STILL FAILS; skipped SQL tests are not acceptance evidence.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed. An interrupted first
  format invocation has no exit result and is retained as unknown, not passed;
  after confirming its process was gone a fresh verify-only invocation passed.
  NuGet direct/transitive audit:23projects, zero vulnerable rows,23lockfiles
  byte unchanged. Python375=371passed/4skipped; Windows-local custody54passed.
  All1301source inputs match31final-phase commands. Diagnostic exporter v1,
  raw TRX hashes/lengths/multiplicity are verified; parentSHA/521/1 are synthetic
  LOCAL coordinates, not hosted provenance. Status is the sole post-validation
  source change; five post-status checks are recorded separately.

See SQL_JOB_PAYLOAD_ADMISSION.md for the compatibility contract and limits.
This is unambiguous application restore admission, not authentication, complete
business-schema enforcement, a new payload byte/allocation budget, SQL-side
transaction verification or a reproduced live SQL exploit. The temporary JSON
document retains the effective64depth default. No SQL connection was opened.

No CRM/user-file operations, infrastructure installation, hosted inspection or
manual workflow operation, main merge, signing/release/deployment or account/
credential/TLS/protocol workaround. One checkout and classified generated
outputs; GitHub holds source history without source snapshots/ZIPs or duplicate
checkouts. All14local failures, hosted SQL/schema/permission/account blockers
and real Docker/GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round520 — quality configuration file admission

- Observed 2026-09-08T06:13:16.371962+00:00; source baselinee27321f on the existing nondefault branch.
  All direct/durable restore, build, test and quality-gate routes now admit
  codingagent.json through the existing bounded no-follow, strict BOM-aware
  SafeFileAccess reader before shell/durable submission or fingerprinting.
  The constructor-captured input-file limit cannot be widened by later options
  mutation. Directory/reparse/IO/oversize/decoding failures no longer become
  optional absence; only initial genuine missing-file metadata permits defaults.
- Cancellation propagates before metadata and command dispatch, and after
  reading/parsing. Config IO/access/JSON/null-or-unsupported-gate errors are
  sanitized without nested errors, Data, private paths or invalid gate values.
  Existing Web JSON case/extension/nullable-command compatibility, command
  allowlists, verify-only format/lint, ordering, durable identities/handler
  version/replay classes and the Replay tuple remain unchanged. File admission
  is not a new closed JSON schema or configuration authentication.
- 240additive tests: executable red104passed/136failed; all88healthy controls
  passed before production edits. Real owned directory links cover24cases
  across root/ancestor/config-directory paths and all four direct/durable
  routes. New cases also cover locks, byte limits, invalid encodings/JSON,
  gate collections, pre-cancellation, six healthy encodings and exact bounds.
  Initial compile-only xUnit1026 was fixed by an added mode assertion before
  executable red. The first implementation target336=320passed/16failed
  exposed unmapped InvalidDataException; production mapping was corrected
  without any test edit or weakened assertion. All failed attempts are retained.
- The verify-only format gate required three precisely reversible whitespace
  corrections in the new test file; no test semantics or assertions changed.
  Final240passed; combined target336passed twice, including96inherited cases.
  All88healthy raw command/durable projections match executable red, both
  targets and the full run. No inherited test file or assertion is edited.
  Full Unit6840=6821passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches519exactly. The full suite STILL FAILS.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed. NuGet direct/transitive
  audit:23projects, zero vulnerable rows, all23lockfiles unchanged. Python375=
  371passed/4skipped; Windows-local custody54passed. All1299source inputs match
  across31final-phase commands. Diagnostic exporter v1 is unchanged; raw TRX
  hashes/lengths/multiplicity match. parentSHA/520/1 are synthetic LOCAL
  coordinates, not hosted provenance. Status is the sole post-validation
  source change; five post-status checks are recorded separately.

Scope/limitations are documented in QUALITY_CONFIGURATION_ADMISSION.md. Actual
Microsoft Learn File.Exists/GetAttributes default-TLS HTTPS response metadata
is retained in classified round520evidence; the web tool returned no usable
text. Current repository source and executable tests establish behavior.
No atomic workspace snapshot or lock through the later subprocess is claimed;
initially absent config may appear later, and new final-file-symlink/race/live
execution coverage is not claimed.

No CRM/SQL access, infrastructure installation, hosted inspection or manual
workflow operation, account workaround, main merge, release or deployment.
One checkout and classified outputs; GitHub holds source history without
per-round source copies/ZIPs, duplicate checkout, binary backups or user-file
cleanup. All14inherited local failures, hosted SQL/schema/permission/account
blockers and real Docker/GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance
remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round519 — file receipt recovery authority

- Observed 2026-09-08T05:47:38.546706+00:00; source baseline528f47d on the existing nondefault branch.
  Strict restore-only JSON options now require the complete current v1/v2
  file receipt shape before Observed/Verified recovery can obtain a mutation
  lease or perform physical create/update/delete. Missing, miscased, duplicate,
  unknown, null nonnullable and incorrectly typed fields are rejected through
  the existing typed parse-integrity boundary; quoted numerics are not accepted.
- Canonical emitters, receipt/operation/node versions, identity and Replay are
  unchanged. Explicit null digests for missing files remain valid, legacy v1
  comparisons still map to ExactBytes, and all four v2comparison pairs work.
  No blanket catch, fallback, weakened hash checks or semantic-check removal.
- 318additive tests use actual first-dispatch receipts and fixture-owned files.
  Recomputed hashes deliberately reach the parser, rather than the mismatch
  guard. Executable red318=68passed/250failed against unchanged production:
  202malformed receipts authorized actual physical changes;48were rejected
  only by later checks. All32positive controls passed from the first red run.
  All24focused create/update/delete cases reproduced physical mutation across
  both schemas and both recovery states. No fixture or assertion correction.
- Final318passed; combined target338passed twice, including all20inherited
  file-mutation cases. Rejections assert unchanged physical bytes/existence,
  directory entries and stored evidence, zero mutation-lease checks, and no
  dispatch, observation, verification or manual-recovery mutation. Positive
  controls cover frozen before/after states, zero lengths and nullable digests.
- Full Unit6600=6581passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches518exactly. The full suite STILL FAILS. Existing test bodies and
  assertions are byte-unchanged; the shared fixture only becomes partial.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor passed. NuGet direct/transitive
  audit:23projects, zero vulnerable rows, all23lockfiles unchanged. Python375=
  371passed/4skipped; Windows-local artifact custody54passed. All1297source
  inputs match across31final-phase commands; the full-suite failure is retained.
  Diagnostic exporter v1 unchanged; raw TRX hashes, lengths and result
  multiplicity match. parentSHA/519/1 are synthetic LOCAL coordinates, not
  hosted provenance. Status is the sole post-validation source change;
  five post-status checks are recorded separately.

This continuation's web tool returned no usable reference text. Round518's
retained PRIMARY-REFERENCES-UNSEALED.json contains the successful default-TLS
HTTPS official-source retrieval and installed reference-pack API evidence.
Upstream main is not installed-source provenance; executable local tests
establish behavior. This is structural validation, NOT authentication of an
unkeyed receipt hash, arbitrary-store-compromise resistance or SQL acceptance.

No CRM/SQL access, infrastructure installation, hosted inspection or manual
workflow operation, account workaround, main merge, release or deployment.
One checkout, classified generated outputs, no versioned source copies/ZIPs,
duplicate checkout, binary backups or user-file cleanup. Reviewed nondefault
publication stores source progress only. All14inherited local failures,
hosted SQL CREATE OS31/CHECK/permission/cleanup/collation and account startup
blockers, and real Docker/GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round518

Verification observed 2026-09-08T05:29:21.423683+00:00. This revision hardens durable command receipt
restoration in both Observed and Verified paths. A matching self-hash previously
allowed permissive JSON restoration to synthesize missing values, including
Succeeded=0, or accept ambiguous/coerced fields before verification and cleanup.

- Require all16v2constructor members, including explicit nullable members;
  reject null nonnullable members, unknown/duplicate/miscased fields and quoted
  numeric values. Use native camelCase, case-sensitive, strict-number options
  with required-constructor and nullability enforcement. A private shared
  restore-only options instance replaces per-call Web defaults. Malformed
  receipts fail with the existing typed integrity parse error before Verify,
  dispatch, reconciliation, external cleanup or manual-recovery mutation.
- CanonicalJsonV1 emission, its existing newline normalization, receipt v2,
  Node/v5, environment/v2 and Replay are unchanged. Positive controls cover all
  six result statuses, zero and long duration values, explicit nullable nulls,
  counters, output text, whitespace and reversed member order. Six normal
  first-dispatch cases verify exact current canonical receipt bytes/hash/schema.
- 214additive cases: corrected executable red214=84passed/130failed against
  unchanged production;114malformed cases returned without any exception,
  while16failed the expected parse-boundary assertion because older downstream
  checks rejected them instead. Final214passed; combined target358passed
  twice, with all existing durable-command contracts included and unchanged.
  The184malformed cases span all16fields and both restoration states; assertions
  check exact typed failure, unchanged stored snapshot, self-consistent hash,
  and absence of subsequent authority/cleanup actions.
- Initial executable red214=54passed/160failed included30positive fixture
  mismatches: the test incorrectly expected CRLF after the unchanged canonical
  emitter normalized it to LF. Only the stderr test datum was changed to LF;
  no assertions were removed or changed. Tests were refrozen, rebuilt and the
  corrected red run completed BEFORE production changes. Both raw runs remain.
  Existing test fixture only becomes partial; inherited bodies/assertions are
  byte-unchanged. No inherited exclusions, renaming or outcome remapping.
- Full Unit6282=6263passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches517exactly; only the214additive rows are separated and verified.
  The full suite STILL FAILS. Python375=371passed/4skipped; Windows-local
  artifact custody54passed. Strict --locked-mode --force restore, Release
  build, verify-only format,19Gates, actionlint and offline strict zizmor pass.
  Direct/transitive NuGet audit covers23projects with zero vulnerable rows;
  all23lockfiles and protected/denied/parked scopes remain unchanged.
- All1296source inputs match across31final-phase commands, with the full-suite
  failure retained. Diagnostic exporter v1 is unchanged; raw TRX hashes,
  lengths and result multiplicity match its projection. parentSHA/518/1 are
  synthetic local coordinates, NOT hosted provenance. Status is the sole
  post-validation source change; five post-status checks are recorded separately.

Original default-TLS HTTPS retrieval of dotnet/runtime JsonSerializerOptions and
Microsoft required-property/nullability documentation succeeded; hashes/lengths
are retained. Installed10.0.11reference-pack APIs were also checked; executable
local tests establish behavior. Upstream main is not installed-source provenance.
This change validates structure, NOT authentication of an unkeyed receipt hash,
resistance to arbitrary store compromise, complete result-semantic validation,
or SQL/live-production acceptance. The current complete v2emitter is unchanged.

No SQL/CRM access, live acceptance, infrastructure installation, hosted inspection
or manual workflow operations, account-blocker workaround, main merge, release
or deployment. One checkout, classified validation outputs, no versioned source
copies/ZIPs, duplicate checkout, backups or user-file cleanup. Reviewed nondefault
source publication stores progress, not production acceptance. Inherited14local
failures, hosted SQL CREATE OS31, CHECK/permission failures, account startup
blocker and all real external acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round517

Verification observed 2026-09-08T05:12:06.286391+00:00. This revision rejects incomplete and malformed
Docker inspect observations in the live durable-command capture reconciliation
and external-cleanup paths. Previously, omitted critical booleans and ExitCode
could become CLR false/zero defaults and authorize recovery or cleanup rather
than fail closed. Null inspect/mount/tmpfs shapes could escape typed conflicts;
nonobject network attachments could pass the name-only check.

- Require explicit HostConfig.Privileged/AutoRemove/ReadonlyRootfs/PublishAllPorts
  and State.Running/ExitCode observations. JsonRequired enforces presence;
  existing nonnullable bool/int conversion rejects null and wrong-type values.
  Correct false/zero values and optional nullable OomKillDisable/Init semantics
  are preserved. Duplicate-property rejection remains unchanged.
- Reject null container/volume inspect elements, null mounts/tmpfs options and
  nonobject network attachments using existing conflict categories. No blanket
  exception catch, success fallback, identity weakening or cleanup bypass.
  The unused legacy FindManagedContainerAsync is unchanged and is not counted
  as production progress. Only DockerCommandCaptureBackend.cs changes behavior.
- Seventy-five additive cases: executable red75=38passed/37failed against
  unchanged production; final75passed. Combined targeted163passed twice,
  including existing execution/capture/runtime-admission contracts. Coverage
  includes missing/null/miscased/wrong-type fields, malformed shapes, duplicate
  fields, dangerous flags, valid running/exit0/exit23 and optional-null controls.
  Rejection checks exact typed outcomes and absence of later run/rm/logs or
  volume removal. Dispatch-volume rejection happens AFTER result-volume creation
  and BEFORE container run; it is not a claim of zero prior side effects.
- The first test build failed with five CS0246 diagnostics due to a missing
  ActionJournal import. Only that import was added; tests were refrozen before
  executable red. This compile-only failure is retained, not called a red test
  run. Existing fixture changes only from sealed to sealed partial; all existing
  test bodies/assertions are byte-unchanged, and new assertions were not weakened.
- Full Unit6068=6049passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every inherited raw name/outcome/error multiplicity
  matches round516 exactly; only the75additive rows are separated and verified.
  No inherited exclusions or remappings. The full suite STILL FAILS.
  Python375=371passed/4skipped; Windows-local artifact custody54passed.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor pass. Direct/transitive NuGet
  audit covers23projects with zero vulnerable rows; all23lockfiles unchanged.
  All1295source inputs match across31final-phase commands. Replay, protected
  scopes and diagnostic exporter v1 remain unchanged. Raw TRX hashes, lengths
  and result multiplicity match the diagnostic projection. parentSHA/517/1 are
  synthetic local coordinates, NOT hosted provenance. Status-only change and
  five post-status checks are recorded separately.

Original HTTPS retrieval of dotnet/runtime JsonRequiredAttribute, Docker inspect
reference and Moby HostConfig succeeded; response hashes/lengths are retained.
These current upstream sources are not pinned installed-runtime provenance.
Tests inject fake CLI observations into actual backend entry points: no live
Docker daemon, sandbox or deployment acceptance was performed. Only the six
selected scalar observations become required; other native optional semantics
remain unchanged.

No SQL/live acceptance, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshots, duplicate checkout, backups or user-file cleanup. Reviewed
nondefault source publication stores progress, not production acceptance.
Inherited14local failures, hosted SQL CREATE OS31, CHECK/permission failures,
account startup blocker and all external acceptance remain unresolved.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round516

Verification observed 2026-09-08T04:51:02.038975+00:00. This revision isolates the bounded Worker
admission wrapper's own diagnostics. Previously, synchronous logging could
prevent an unavailable decision, delay cooperative timeout cancellation, or
retain a physically settled inner check and block admission recovery.

- One queued/running diagnostic callback is retained per gate instance, using
  non-flow ThreadPool dispatch. Capacity is acquired before scheduling; busy,
  rejected and throwing submissions are dropped without inline fallback or
  recursive logging. Accepted capacity is released only by physical callback
  settlement. This is lossy best-effort operational logging, not durable audit.
- The original four-argument constructor and singleton DI wiring remain intact;
  an internal scheduling seam enables deterministic queue/fault tests. Only the
  BoundedWorkerExecutionAdmissionGate region changed. Other gate classes, physical
  inner-flight ownership, decisions, timeout values, caller cancellation, late
  result rejection and cooperative cancellation callback behavior are unchanged.
  Fault-log closures capture exception type strings, not raw provider exceptions;
  fixed templates, severity, timeout value and null exception payload remain.
- Twenty-eight additive regressions: original and corrected-fixture executable
  red28=7passed/21failed against original production; final28passed. Combined
  targeted129passed twice, including existing Worker, health and construction
  contracts. Coverage includes blocking/faulting loggers, timeout cancellation,
  late success/fault rejection and recovery, shared flight/caller cancellation,
  concurrent/reentrant/queued/running dispatch, scheduler rejection/faults,
  AsyncLocal/Activity non-flow and sanitized structured/retained payloads.
- The first patched target was129=128passed/1failed due to the new cancellation
  observation fixture. A separate .NET10.0.11 probe reproduced disposal of an
  earlier registration before callback delivery despite actual cancellation.
  Only that fixture was corrected to observe the cooperative cancellation;
  assertions are unchanged. Production was restored byte-for-byte for a second
  frozen executable red, then the identical patch was reapplied. Both red runs
  and the first failed patched target are retained, not omitted from evidence.
- Full Unit5993=5974passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every raw name/outcome/error multiplicity matches round515
  exactly, without exclusions or remappings. The full suite still fails. New
  Integration tests run explicitly outside the unchanged full-solution filter.
  Python375=371passed/4skipped; Windows-local artifact custody54passed.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor pass. Direct/transitive NuGet
  audit covers23projects with zero vulnerable rows; all23lockfiles unchanged.
  All1294source inputs match across31verified-phase commands. Replay, protected
  scopes and diagnostic exporter v1 remain unchanged. Raw TRX hashes, lengths
  and result multiplicity match the diagnostic projection. parentSHA/516/1 are
  synthetic local coordinates, NOT hosted provenance. Status-only change and
  five post-status checks are recorded separately.

A blocked logger can retain its single diagnostic callback and outlive a host;
there is no host-stop, forced-kill or global ThreadPool availability guarantee.
Noncooperative inner work or synchronous cancellation callbacks can STILL retain
one denied admission flight. This change does not bypass that flight by launching
repeated work, nor repair other reapers' blocking logging.

No SQL/live acceptance, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshots, duplicate checkout, backups or user-file cleanup. Fresh
reviewed nondefault source publication stores progress, not production acceptance.
Hosted SQL CREATE OS31, CHECK/permission failures and external acceptance remain.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round515

Verification observed 2026-09-08T04:27:35.264060+00:00. This revision prevents noncatastrophic logger
exceptions from breaking command-approval expiry recovery. Previously, a row
conflict/integrity diagnostic could abort scanning and prevent cursor publication,
starving later approvals. Summary logging could classify a successful sweep as
failed; error/disabled logging could escape the background service.

- Five operational log calls now use a private exception-only guard. Original
  templates, structured values, severity and store exception identities remain.
  No fallback or recursive logging was added. OutOfMemoryException and
  StackOverflowException are excluded from containment. This is best-effort
  operational logging, not durable audit delivery; a synchronously blocking or
  non-cooperative provider can STILL stall this reaper. No blocking-isolation
  claim or duplicated dispatcher is introduced by this revision.
- Store transitions, unavailable/unrecognized failure abort-and-retry behavior,
  batch/page limits, fair cursor rotation, startup barrier, cancellation checks,
  metrics helper, SQL and authorization are unchanged. Real cancellation still
  interrupts before a subsequent transition, even when a row logger also throws.
- Twenty-two additive executable regressions were frozen before production
  edits: red22=4passed/18failed; final22passed. Combined targeted105passed twice,
  including prior expiry sweeps, reaper startup and cleanup logging contracts.
  Tests cover in-page and cross-sweep fairness, ordinary/cancellation/aggregate
  logger faults, real LoggerFactory aggregation, real Host continuation, exact
  summary/row payloads, outcomes, disabled execution and original store failures.
  One initial test compile error (MeterName instead of SourceName) was corrected
  before executable red; its failed build is retained, with no assertion change.
- Full Unit5993=5974passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every raw name/outcome/error multiplicity matches round514
  exactly, without exclusions or remappings. The full suite still fails. New
  Integration tests run explicitly outside the unchanged full-solution filter.
  Python375=371passed/4skipped; Windows-local artifact custody54passed.
- Strict --locked-mode --force restore, Release build, verify-only format,
  19Gates, actionlint and offline strict zizmor pass. Direct/transitive NuGet
  audit covers23projects with zero vulnerable rows; all23lockfiles unchanged.
  All1293source inputs match across31final commands. Replay, denied/parked scopes
  and diagnostic exporter v1 remain unchanged. Raw TRX hashes, lengths and
  result multiplicity match the diagnostic projection. parentSHA/515/1 are
  synthetic local coordinates, NOT hosted provenance. A status-only edit and
  five post-status checks are recorded separately.

No SQL/live acceptance, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshots, duplicate checkout, backups or user-file cleanup. Fresh
reviewed nondefault source publication stores progress, not production acceptance.
Hosted SQL CREATE OS31, CHECK/permission failures and external acceptance remain.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round514

Verification observed 2026-09-08T04:09:55.324559+00:00. This revision isolates best-effort Developer-session
cleanup reaper logging. Previously, an information logger exception could label a
successful cleanup as a sweep failure; an error logger exception could escape the
background service, and a blocking logger stalled subsequent sweeps and shutdown.

- The real reaper now dispatches operational logs through one retained queued or
  running callback per instance. Admission precedes non-flow ThreadPool queueing;
  busy/closed/rejected logs are dropped. Callback and scheduler faults do not
  invoke fallback or recursive logging. Ambient AsyncLocal/Activity scope does
  not flow into the provider. The existing structured counts, fixed log templates
  and original sweep exception identity are preserved.
- StopAsync, Dispose, application shutdown, and loop settlement close admission.
  A callback not yet claimed when closure is observed is discarded. A running
  provider retains its slot until physical settlement; closing does not release
  that slot, await logging or pretend to forcibly terminate provider code. This
  is an instance-local bound, not a global ThreadPool availability guarantee.
  These logs may be lost and are not durable audit delivery. Saturating diagnostic
  counters are in-process state, not new exported metrics.
- The cleanup operation, authority/leases, startup barrier, poll validation,
  cancellation and cleanup-outcome counters are unchanged. No shared/TLS logging
  component, existing test assertion/skip, dependency or SQL definition changed.
- Twenty-four additive regressions were frozen before production edits. Retained
  red:24=3passed/21failed. Final24passed; combined targeted coverage78passed twice,
  including the existing host-startup and cleanup metric-export contracts. The
  new class is explicitly targeted; it is outside the unchanged full-solution
  Integration filter. Fault/blocked-provider, host lifetime, no-flow, exact log
  payload, concurrent capacity, reentrant admission, rejection, cancellation,
  physical settlement, closure and saturating-counter contracts execute locally.
- Full Unit5993=5974passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every raw name/outcome/error multiplicity is identical to
  round513, without exclusions or remappings. The full suite still fails.
  Python375=371passed/4skipped; Windows-local artifact custody54passed.
- Strict locked --force restore, Release build, verify-only format,19Gates,
  actionlint and offline strict zizmor pass. The23-project direct/transitive
  NuGet audit reports zero vulnerable rows and all23lockfiles are unchanged.
  All1292source inputs match across31final commands. Replay, all denied/parked
  scopes and diagnostic exporter v1 are unchanged. Raw TRX hashes, lengths and
  result multiplicity match the diagnostic projection. parentSHA/514/1 are
  synthetic local coordinates, not hosted provenance. A status-only edit and
  five follow-up checks are recorded separately.

No user/CRM SQL access, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshots, duplicate checkout, backups or user-file cleanup. A reviewed
fresh nondefault source push stores progress, not acceptance. Historical SQL
CREATE OS31, CHECK-definition/permission failures and external acceptance remain.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Earlier local verification: round513

Verification observed 2026-09-08T03:53:14.580773+00:00. This revision repairs SQL test-fixture teardown
reliability, not production startup or database admission. Dispose previously
removed an owned database name before its drop attempt; the first exception
aborted the loop and lost that failed ownership record. Historical CREATE
DATABASE OS31 failures do not establish this cleanup defect as their cause.

- The actual collection fixture now delegates its original drop operation to a
  bounded cleanup pass. That pass validates arguments before consuming ownership,
  snapshots pending names, attempts every snapshot entry once, retains each failed
  name, and throws AggregateException after all attempts. Each wrapped error names
  the owned database and preserves the original exception. Successful entries are
  not retried; late registrations wait for a later pass. Retention enables an
  explicit later Dispose call; no automatic retry or eventual success is promised.
- The master connection, DROP batch and parameters are byte-identical. Creation
  still registers ownership only after CREATE succeeds. Failed CREATE does not
  claim a potentially preexisting database. Reset still preserves prior database
  generations and publishes only after fresh schema/admission initialization.
  Production C#/SQL, permissions, skips and all existing test assertions are unchanged.
- Seventeen additive local contracts exercise the real cleanup helper with
  synchronous/asynchronous faults, cancellation, first/middle/last failure,
  multiple original exception identities, retry, pending work and late ownership.
  Source-wiring guards check the actual Dispose and CREATE boundaries; the existing
  Reset guards remain. No live SQL connection or drop was executed locally.
- Initial frozen red:17=5passed/12failed. One newly authored Roslyn guard falsely
  differed because nested interpolated raw SQL indentation changed in its expected
  string. Before implementation, corrected only that new expected-body indentation,
  retained both frozen hashes and the exact amendment, then observed amended
  red17=6passed/11failed. All17now pass. The full selected target is133=
  52passed/81skipped twice. The original SQL operation was never changed to fit a test.
- Full Unit5993=5974passed/14failed/5skipped; selected Integration1532=
  1005passed/527skipped. Every pre-existing raw name/outcome/error multiplicity
  matches round512 exactly, without excluded rows or name remapping. The full
  solution still fails. Python375=371passed/4skipped; Windows-local artifact
  custody54passed. These are not full-platform or production acceptance.
- Strict locked --force restore, Release build, verify-only format,19Gates,
  actionlint and offline strict zizmor pass. The23-project direct/transitive
  NuGet audit reports zero vulnerable rows; all23lockfiles are unchanged.
  All1290source inputs match across31final commands. Replay, all denied/parked
  scopes and diagnostic exporter v1 remain unchanged. The diagnostic projection
  matches raw TRX hashes, lengths and result multiplicity; parentSHA/513/1 are
  synthetic local coordinates, not hosted provenance. The status-only edit and
  five follow-up checks are recorded separately.

No user/CRM SQL access, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshot, duplicate checkout, backup or user-file cleanup. A reviewed
fresh nondefault source push stores progress, not acceptance. Runtime/schema
admission, protected failures and full external GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR acceptance remain unresolved. Only CRM integration is paused.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round512

Verification observed 2026-09-08T03:02:55.966084+00:00. This revision repairs the direct lifecycle CHECK
negative-test fixture, not production SQL. Its INSERT omitted two NOT NULL,
no-default project-scope columns. Status4 also omitted required decision
authorization and set UpdatedAt one second before ConsumedAt, independently
violating Lifecycle before the intended NULL fencing-token assertion could be
isolated. Status3 intentionally omits DecisionActor. The retained hosted505
rows for both tests failed earlier during CREATE DATABASE with OS error31;
those historical failures do not demonstrate these INSERT defects or their repair.

- The original negative entry point delegates to a shared private generator.
  Complete controls differ only in DecisionActor for status3 or the consumed
  fencing token for status4. The existing negative test bodies, 547 assertion,
  constraint-name assertion and configured SQL availability policy are unchanged.
  Production constraints, procedures, permission denials and defaults are untouched.
- INSERT supplies every current table column explicitly. Project scope reuses
  the fixture's explicit source identity. The status4 authorization is a canonical
  dummy digest solely for the direct CHECK fixture, not real operator credential
  authorization. Expired authorization remains NULL. UpdatedAt equals consumption
  time for status4. The pre-existing constraint-isolation preamble is unchanged;
  this is not validation with all foreign keys and other CHECKs enabled.
- Regressions inspect the actual generated INSERT against production column DDL,
  independently derived project digest, exact terminal evidence and single-field
  control differences. They do not simulate SQL Server semantics. A new dedicated
  SQL theory inserts the complete control, requires 547/lifecycle-name for the
  negative row, and checks that the rejected insert did not add a row. Its two
  intended cases are unavailable locally and appear as one skipped theory row;
  no SQL execution or live positive/negative acceptance is claimed.
- Initial red was12failed/13passed/1skipped. Before implementation, control review
  found the additional UpdatedAt inconsistency: the newly added expectation was
  corrected and two focused chronology regressions added, with the original
  frozen hash, amendment delta and second frozen hash retained. The amended
  genuine red was14failed/13passed/1skipped. After implementation all27new local
  contracts pass; the SQL theory remains1skip. The full two-class target is
  155=94passed/61skipped twice. No pre-existing assertions were altered.
- Full Unit5993=5974passed/14failed/5skipped; selected Integration1515=
  988passed/527skipped. Every pre-existing raw name/outcome/error multiplicity
  matches round511 exactly, without excluded rows or name remapping. The full
  solution still returns failure. Python375=371passed/4skipped; Windows-local
  artifact custody54passed. These are not full-platform or production acceptance.
- Strict locked --force restore, Release build, verify-only format,19Gates,
  actionlint and offline strict zizmor pass. The23-project direct/transitive
  NuGet audit reports zero vulnerable rows; all23lockfiles are unchanged.
  All1289source inputs match across31final commands. Replay, all denied/parked
  scopes and diagnostic exporter v1 remain unchanged. The diagnostic projection
  matches raw TRX hashes, lengths and result multiplicity; parentSHA/512/1 are
  synthetic local coordinates, not hosted provenance. The status-only edit and
  five follow-up checks are recorded separately.

No user/CRM SQL access, infrastructure installation, hosted run inspection/manual
start/rerun, account-blocker workaround, CRM integration, main merge or deployment.
No source snapshot, duplicate checkout, backup or user-file cleanup. A reviewed
fresh nondefault source push stores progress, not acceptance. Other runtime,
protected, hosted and external GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR gaps
remain unresolved. Only CRM integration is paused.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round511

Verification observed 2026-09-08T02:49:14.498929+00:00. This revision repairs test-fixture parameter drift
in the durable-command-approval and action-journal-schema test classes. Retained
hosted505 evidence reports a missing mandatory project-scope parameter; current
fixture Create calls omit both project-scope parameters and Decide calls also
omit the mandatory decision-authorization digest. Production callers, SQL
signatures/guards, permissions, lockfiles and Replay are not changed.

- Existing Create/Decide parameter construction was extracted into private
  factories used by the actual SQL execution helpers. Exact construction-block
  parity was checked before additions, including the duplicated grant path.
  All existing test bodies and assertion-line multiplicities are preserved;
  execution/reader/connection behavior and negative fixture overrides remain.
- Each fixture explicitly chooses a test-only source identity and computes its
  project digest with SourceMutationIdentity. Authorization uses the existing
  actor/Approver/project protocol, including each schema test's actor argument.
  This is not a production default or a scope inferred from a lease or owner.
  Expire/Consume/Load/AssertNo helpers receive no operator-only parameters.
- Sixteen additive local tests, frozen before the parameter fix, execute the
  actual factories. They compare complete parameter names/types/string sizes
  against SQL declarations, independently verify digest preimages and preserve
  negative digest/node/fence overrides. Before implementation: 7 failed /9passed.
  Afterward all16pass; the complete two-class target is67passed/60skipped twice.
  Existing SQL availability/skip behavior and negative SQL assertions are not
  relaxed. No dedicated SQL instance is configured, so historical hosted
  lifecycle/security failures are not claimed resolved by this local result.
- Full Unit:5993=5974passed/14failed/5skipped. Selected Integration:
  1487=961passed/526skipped. Every pre-existing raw test-name/outcome/error
  multiplicity matches round510, with no exclusions or name mapping. The
  solution command still fails; the16added passing rows are recorded separately.
- Strict locked --force restore, Release build, verify-only format, all19Gates,
  actionlint and offline strict zizmor passed. The23-project direct/transitive
  vulnerability audit has zero vulnerable rows; all23locks are byte-identical.
  Python375=371passed/4skipped; Windows-local artifact custody54passed.
- All1288source inputs match the31final validation commands. The v1 diagnostic
  matches raw TRX hashes/lengths and result multiplicities; parentSHA/511/1 are
  synthetic local coordinates, not hosted provenance. The status-only edit and
  five follow-up checks are recorded separately. A preparation insertion marker
  matched both Decide and Expire and was rejected before writing the schema
  fixture; the partial durable edit and exact guarded recovery are retained.

No live SQL, hosted run inspection/manual start/rerun, account-blocker workaround,
CRM integration, deployment, source snapshot, duplicate checkout or user-file
cleanup. Reviewed nondefault source publication stores progress, not acceptance.
Other runtime/protected/hosted and external GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR acceptance gaps remain. Only CRM integration is paused.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round510

Verification observed 2026-09-08T02:26:31.607610+00:00. This revision adds the documented
ROLE token type alongside DATABASE ROLE in the runtime, command-approval
operator, commit-retention recovery and LLM-token recovery database-role SQL
projections. Microsoft's sys.user_token reference was retained over verified
HTTPS with its digest. Historical hosted505 reported zero database role rows,
but did not capture native token rows/types: that symptom is consistent with
this projection gap, not proof of its cause or of successful startup after this
change. No new SQL or hosted startup acceptance is claimed.

- Each production file adds only `OR tokens.[type] = N'ROLE'`. Reversing that
  addition reproduces its round509 bytes exactly. Role identities, usage values,
  duplicates, ordering, strict C# role allowlists and rejection behavior, native
  SERVER function arguments and all other SQL/C# remain unchanged. Application
  roles, users, Windows groups and prefix matches are not added to the selector.
- Tests were frozen before implementation. Twelve new local command/policy
  cases verify the exact raw projection, whole-query boundary and actual four
  validators' rejection of extra/duplicate/null/invalid-usage rows. Eight
  intended dedicated SQL cases cover native projection parity and controlled
  SQL rows passed to the actual policies; the two theories are locally skipped
  as two rows because no dedicated instance is configured. These are not live
  acceptance results, and no user/CRM SQL was used.
- Four prior SERVER-contract expected hash literals were updated only for the
  planned role predicate; no assertions were removed. Before implementation,
  the combined target was 8 failed / 20 passed / 3 skipped. Afterward it was
  28 passed / 3 skipped twice, including 12 passed / 2 skipped new additions.
  The raw full-result delta is retained. Exactly four existing parameterized
  names change with their hash arguments; an explicit one-to-one mapping proves
  unchanged outcomes/errors and multiplicity, with no excluded rows. This is
  not an unconditional claim of raw test-name multiset identity.
- Full Unit: 5993 = 5974 passed / 14 failed / 5 skipped. Selected Integration:
  1471 = 945 passed / 526 skipped. All other existing outcome/error multiplicities
  match round509; the solution command still returns failure. Windows-local
  artifact custody: 54 passed. Python contracts: 375 = 371 passed / 4 skipped.
- Strict locked `--force` restore, Release build, verify-only format, all19
  applicable Gates, actionlint and offline strict zizmor passed. All23lockfiles
  are unchanged; the23-project direct/transitive audit reports zero vulnerable
  rows. Replay tuple and denied/parked scopes remain unchanged.
- All1287source inputs match across the31final validation commands, with no
  mutation during execution. The unchanged v1 diagnostic export matches raw
  TRX hashes, lengths and result multiplicities. ParentSHA/510/1 are synthetic
  local coordinates, not hosted provenance or authority. The subsequent
  status-only edit and its follow-up checks are recorded separately.

No new hosted run was inspected, manually started or accepted; the known
hosted506 startup blocker was not retried or bypassed. Other SQL CHECK/runtime,
protected, historical Python/TLS/allocation and live GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR gaps remain unresolved. Only CRM integration is paused.
A reviewed nondefault source push stores a version, not a merge, release or
deployment. No duplicate checkout, source snapshot, backup or user-file cleanup.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round509

Verification observed 2026-09-08T02:07:05.144574+00:00. This revision corrects only the
server-level HAS_PERMS_BY_NAME class argument in the runtime, command-approval
operator, commit-retention recovery and LLM-token recovery permission validators.
The retained hosted505 true-login positive case reports NULL for CONTROL SERVER,
ALTER ANY LOGIN and IMPERSONATE ANY LOGIN. The generated queries supplied a NULL
securable but the logical SERVER class; Microsoft's official server-permission
example uses NULL for both arguments. The reference was retrieved over verified
HTTPS and retained with its digest; this is not new hosted execution evidence.

- Only the function's second argument maps SERVER to NULL; nonserver classes are
  passed through unchanged. Logical SERVER payload/result labels, rule ordinals,
  forbidden expectations, engine-capability gating, native NULL/0/1 results,
  USER/LOGIN/column checks and all C# rejection logic remain unchanged. Reversing
  the one argument change reproduces the original bytes of each production file.
  No COALESCE-to-zero, NULL bypass, role allowlist relaxation or grant was added.
- Sixteen additive command contracts were frozen before production changes.
  Expected red was4failed/12passed/1skipped; all4failures identified the missing
  NULL class mapping. After implementation, all16contracts passed twice. Command
  hashes preserve every other SQL expression, and server rules still require all
  three dangerous permissions to be absent. Existing tests were not edited.
- Four intended dedicated SQL cases execute the actual validation command's
  permission projection and compare it to native NULL,NULL results under the
  isolated administrative fixture, retaining dangerous grants as1rather than
  manufacturing zero. They are not least-privilege startup acceptance. No local
  dedicated SQL connection is configured; xUnit records the disabled theory as
  **one skipped row**, not four executed cases. Existing live positive-login and
  negative-permission scenarios remain unchanged and unaccepted here.
- Strict locked --force restore, Release build, verify-only formatting,19Gates,
  actionlint, offline strict zizmor and23-project direct/transitive NuGet audit
  passed; zero vulnerable rows were returned. The23lockfiles, protected sources
  and Replay tuple remain unchanged. Related Python was375=371passed/4skipped;
  Windows-local custody54passed does not establish Linux custody acceptance.
- Full Unit remains **5993 =5974passed/14failed/5skipped**. Selected Integration
  is **1457 =933passed/524skipped**. All preexisting raw test-name/outcome/error
  multisets match508 exactly; the only additions are16passes and1skip. The full
  solution command still returns failure. All1285source inputs match across the
  31final validation commands, without input mutation during execution. The
  unchanged v1 diagnostic projection matches raw TRX hashes, lengths and result
  multiplicities; parentSHA/509/1 are synthetic local coordinates, not hosted
  provenance or authority. The subsequent status-only edit is recorded separately.

The same historical positive-login failure also reports zero database role-token
rows; that defect is not addressed or accepted by this scope. No new hosted run
was inspected, manually started or accepted, and the known hosted506 startup
blocker was not retried or bypassed. Other SQL CHECK/runtime failures, protected
failures, historical Python/TLS/allocation issues and actual GitHub/Azure/
Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved. Denied and parked
scopes stay untouched; only CRM integration is paused. Any reviewed nondefault
source publication is version storage, not a merge, release or deployment.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round508

Verification observed 2026-09-08T01:52:33.571511+00:00. This revision changes only the result
capture of three returning RunAttempts UPDATE statements so they can retain the
enabled UPDATE deadline trigger. It does not weaken database admission contracts.

The first successful pinned hosted505 download established run34172634960/
attempt1, mandatory job101895757843, HEAD5f9e65a5a75622fbbbf259a41dd6a1bfc389ff78,
completed/failure at2026-09-08T01:05:21Z. Its675107-byte diagnostic artifact matched
the observed SHA256 and size; the2173880-byte raw log was retained. Hosted Unit
was **5995 =5976passed/15failed/4skipped**, Integration **5233 =4869passed/
357failed/7skipped**, both run outcomes Failed. Actual production stacks point to
finalization and LLM authorization returning direct OUTPUT against AgentRunAttempts
with its enabled AFTER UPDATE trigger. There are21alias plus17direct error-message
occurrences, not38proven unique tests; the earlier37parsed blocks are not a
unique-test count either. Raw CHECK definitions were not obtained and no CHECK
normalization is justified by these diagnostics.

- BeginRunAttemptFinalizationAsync and TransitionRunAttemptAsync now capture the
  existing six returned columns into a typed table variable and then SELECT the
  same columns in the same order. AuthorizeDispatchAsync similarly captures the
  existing integer authorization count. Empty matches remain empty; no independent
  insert fabricates success. UPDATE assignments, predicates, locks and arithmetic
  retain their exact normalized pre-edit hashes after removing the new INTO clause.
- The UPDATE-only deadline trigger, error51045 mapping, serializable commit/
  rollback code, lease fencing, schema/grants and PrepareRunAttemptAsync INSERT
  are unchanged. The official Microsoft OUTPUT rule was retrieved over verified
  HTTPS. Source compatibility checks are not actual SQL execution acceptance.
- Eight additive source contracts were frozen before implementation. The first
  build found only xUnit2013 in a new assertion; an equivalent Assert.Single fixed
  that analyzer error and tests were refrozen with production unchanged. Expected
  red then recorded3failed/5passed/3skipped rows. After the three SQL edits, all8
  source cases passed, including repeated verification. Original compiler and red
  results remain evidence, not passing current-input results.
- Five dedicated live cases cover public dispatch/finalization/idempotency,
  no-match result shapes and unchanged accounting, and deadline-trigger rejection/
  rollback. No dedicated SQL instance is configured locally, so they did not run:
  xUnit emits3skip rows because a disabled theory is reported as one row. No user
  or CRM database was used. Success, error propagation and concurrent SQL behavior
  still require a permitted real SQL run; none of the357hosted failures is claimed
  resolved by a hosted rerun.
- Strict `--locked-mode --force` restore, Release build, verify-only formatting,
  19applicable Gates, actionlint and offline strict zizmor passed. The23-project
  direct/transitive NuGet audit returned zero vulnerable rows. All23lockfiles,
  protected sources, workflow/exporter v1 and Replay tuple are unchanged.
- Full local Unit remains **5993 =5974passed/14failed/5skipped**. The unchanged
  selected Integration filter now records **1440 =917passed/523skipped**. Existing
  raw test-name/outcome/error-message multisets match506 exactly; the only additions
  are8source passes and3SQL skip rows. The full-suite failure exit remains. Related
  Python **375 =371passed/4skipped** and54Windows-local custody cases passed.
  All31final command records used the same1283source inputs with no mutation during
  execution. This status update is reviewed separately after those commands.
- The unchanged v1 diagnostic projection matches raw TRX hashes, sizes and result
  multiplicities. parentSHA/508/1 are synthetic local coordinates, not hosted
  provenance, signature or acceptance evidence.

Previously observed hosted506 run34175247883 failed at startup with zero validation
steps; GitHub's annotation cited failed recent account payments OR a spending-limit
increase. No particular alternative is inferred, and no billing/permission/paid
feature change, manual rerun, workflow dispatch or bypass repository is used.
Reviewed source-only nondefault publication is version storage, not acceptance.

CHECK/privilege and other hosted runtime failures, protected Unit failures,
historical Python/WindowsTLS/allocation incidents, private code-scanning settings,
and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remain unresolved.
Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round506

Verification observed 2026-09-08T00:54:44.160164+00:00. This revision preserves independent
Linux evaluation-artifact custody evidence after an earlier mandatory test or
diagnostic failure, without changing the overall failed job into success.

The first successful bounded hosted504 artifact/log downloads pinned
run34171572520/attempt1, mandatory job101892732276 and
HEAD152693653a1018ea7c275452978e17b0013fed4f. The571897-byte diagnostic artifact
matched GitHub's exact size and SHA256; ZIP paths, sizes and entry types were
checked before reading the single report in memory. The198049-byte job log is
retained byte-for-byte. Hosted Unit was **5995 =5976passed/15failed/4skipped**
(protected formatter1/catalog14). Integration recorded **3672 =3665passed/
0failed/7skipped**, but its run outcome was Failed: the log explicitly reports
an aborted testhost with an unhandled disposed CancellationTokenSource. The
zero failed-row count and console success line are **not Integration/SQL
acceptance**. The anonymous stack does not identify a caller; no SQL CHECK
definition was obtained, and no SQL normalization or protected lifecycle fix
is claimed. The separate custody step was skipped and its upload failed because
its expected TRX did not exist.54earlier EvaluationCommandTests rows are not
acceptance of that separate custody step.

The original custody step retains its unconditional execution contract, exact
command/filter and failure propagation. A supplemental step uses the same
command only when the job already failed, the workflow is not cancelled,
mandatorySQL reached success/failure, post-test storage admission succeeded,
and the original custody step was skipped. Original success, failure or
cancellation never triggers a retry. The original upload remains always-on,
with missing evidence treated as an error. No continue-on-error, changed test
selection, restore-policy bypass, changed action pin, permission expansion or
release bypass was added. The mandatory diagnostic exporter remains v1.
GitHub's official status-expression documentation was retrieved over verified
HTTPS; the local condition model is not proof of actual hosted scheduling.

Validation on the existing Windows host:

-14new workflow test methods passed twice, covering256modeled combinations.
 52unchanged ProductionWorkflowContractTests and54Windows-local custody tests
 passed. The54Windows passes do not establish Linux acceptance.
-The related Python selection was **375 =371passed/4skipped**. Adding one real
 explicit dotnet test command increased the strict no-restore inventory from27
 to28: exactly three equality expectations were maintained, not relaxed. Two
 added negative mutations prove removal of --no-restore and addition of a
 restore-enabling override on the supplemental step are both rejected. The
 validator and all other original test assertions remain unchanged.
-The first proposed design was rejected by the existing C# no-if assertion,
 adding one Unit failure. It was not uploaded and that assertion was not edited.
 Initial parser correction, expected-red results, the rejected design's full
 regression, and v2's three stale-inventory failures remain recorded separately;
 they are not passing current-input evidence.
-Strict `--locked-mode --force` restore, Release build, formatting,19applicable
 Gates, actionlint, offline strict zizmor and23-project direct/transitive NuGet
 audit passed; zero vulnerable rows were returned. The final phase contains33
 command records, with71records across retained phases. All1281final source
 inputs were compared with the build, with no mutation during any command.
 The23lockfiles, protected sources and Replay tuple remain unchanged.
-Full Unit remains **5993 =5974passed/14failed/5skipped**. The unchanged selected
 Integration suite remains **1429 =909passed/520skipped**. Raw test-name/outcome/
 error-message multisets match505 exactly; the full-suite failure exit remains.
 The unchanged v1 projection matches raw TRX hashes, byte lengths and result
 multiplicities. ParentSHA/506/3 are synthetic local coordinates, not hosted
 provenance or authority.

A fresh read at2026-09-08T00:49:47.409653Z found hosted505
run34172634960/attempt1 still in progress, not accepted. This workflow correction
does not fix the protected failures or testhost abort, establish disk recovery,
size workload reserves, or complete actual Linux custody acceptance. Prior495/
498allocation incidents, earlier broader Python/WindowsTLS failures, disabled
private-repository code scanning, and real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR acceptance remain unresolved. Denied and parked scopes remain
untouched; only CRM integration is paused.

Source history remains in GitHub through reviewed nondefault branch pushes;
one active checkout and Git metadata remain locally. All generated evidence
stays in the existing classified archive. No user/unknown files were moved or
deleted, and no source snapshots or duplicate checkout were created.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round505

Round505 adds **non-destructive CI storage reserve admission**, prompted by an
actual hosted runner failure, not an inferred SQL schema correction. Hosted501
run34168659255/attempt1, job101884633260 reports `No space left on device` while
writing its runner diagnostic log. Its completed/failure parent still exposes
nonterminal child steps and no artifacts. One verified, credential-free signed
log read returned404; it was not retried or routed through another transport.
Actual failing SQL CHECK definitions remain unavailable.

The production-validation workflow now checks workspace, runner temporary and
Docker data-root filesystems before restore, before mandatorySQL tests, after
those tests even on failure, and before image builds. The Docker root comes from
`docker info`, not a guessed path. Each role must expose at least **1GiB available
bytes and10000available inodes**. The check uses caller-available counts rather
than root-reserved free capacity; missing paths, unavailable/invalid counters or
insufficient reserves fail closed. It emits only role labels, numeric counters,
phase/status and UTC time, not paths or OS exception details. The stdlib-only
helper does not delete files, remove databases, allocate a reserve, suppress a
failure, resize a runner, change permissions, or alter SQL fixtures. Existing
mandatorySQL selection, always-on diagnostic projection/upload and direct/transitive
NuGet audit remain intact. The diagnostic exporter remains unchanged at v1.

**These floors are an early rejection policy, not measured workload sizing.**
They neither bound within-phase growth nor supervise running test processes;
this change cannot guarantee that the runner avoids ENOSPC, finishes uploading
evidence, or has recovered from the observed incident. Linux filesystem counters
were simulated in local tests, not measured on a hosted Linux runner. A real CLI
invocation on this Windows host separately rejected unavailable statvfs data.

Validation on the existing Windows host:

-22new unittest methods passed twice; the related Python workflow selection was
  **359 =355passed/4skipped**. Coverage includes exact and just-below byte/inode
  floors, reserved-block distinction, each required role, missing/invalid/unknown
  data, sanitized CLI failures, read-only canaries and required workflow wiring.
  Initial test collection hit one quote-escaping SyntaxError; that record is
  retained. Only the quote syntax was corrected before refreezing tests and
  implementation. The corrected absent-implementation red had18missing-module
  errors and5missing-checkpoint subtest failures across22methods; it is not a
  reproduction of actual disk exhaustion. No existing test expectation changed.
-Strict `--locked-mode --force` restore, Release build, formatting,19applicable
  Gates and23-project direct/transitive vulnerability audit passed, with zero
  vulnerable rows.31command records and1280source inputs were compared; every
  command preserved its input bytes. Corrected tests remained frozen. The23locks,
  protected sources and Replay tuple are unchanged.
-Full Unit remains **5993 =5974passed/14failed/5skipped**. The unchanged selected
  Integration suite remains **1429 =909passed/520skipped**. Raw test-name/outcome/
  error-message multisets exactly match504, including all14inherited protected
  catalog failures. Full-suite failure exits were not suppressed. The unchanged
  v1 projection matches raw TRX hashes, lengths and result multiplicities;
  parentSHA/505/1 are synthetic local coordinates, not hosted provenance.

A separate fresh observation of hosted504 run34171572520/attempt1 shows failure:
mandatorySQL tests failed, diagnostic projection/upload succeeded, protected
Linux custody tests were skipped and their evidence upload failed. Three
artifacts are listed. Its mandatory-job annotations do not report ENOSPC; that
absence does not establish a disk fix. Those artifacts/logs have not been
retrieved in this round, so no serialized SQL definition or new failure cause is
claimed. Code scanning remains unenabled; no repository settings were changed.

Prior495/498 allocation incidents, earlier fullPython4324/84failures/243errors/
46skips,24WindowsTLS failures and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
GHCR acceptance remain unresolved. Denied and parked scopes are unchanged.
Source versions stay in GitHub through reviewed nondefault branch pushes; one
active checkout remains. All generated output stays in the existing classified
archive. No user files, unknown directories or existing archives were moved or
deleted, and no source snapshots or duplicate checkout were created.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round504

Verification observed 2026-09-07T23:53:41.532277+00:00. This revision closes a full semantic-source
admission gap: prompt indexing counts truncated display text, whereas Roslyn
rereads complete admitted C# snapshots and retains their syntax trees. The prompt
character budget therefore did not bound aggregate full source submitted to the
semantic parser. Reproductions used small synthetic inputs, not memory exhaustion
or an attack against a live service.

- Add `Agent:MaxSemanticSourceCharacters` (environment setting
  `Agent__MaxSemanticSourceCharacters`), default8,000,000, valid1..50,000,000
  decoded UTF16 code units per indexing invocation. Its default is explicit in
  the API configuration and validated at production startup. Direct analyzer
  callers also reject invalid capacities, including an empty source index.
- Capture the capacity once per invocation. After existing sensitive-content and
  exact content-hash checks, charge actual decoded full source against remaining
  capacity before `CSharpSyntaxTree.ParseText`. Subtraction cannot overflow or
  wrap. A fixed IOException rejects excess input; no source is silently skipped,
  truncated for parsing or returned as a partial public index. Operators must
  narrow repository scope or deliberately provision and raise the validated
  limit. Display truncation and full below-limit semantic behavior are unchanged.
- This is an aggregate parsed-C#-input limit, not a bound on total processRSS,
  parser complexity, per-file decoding allocation or concurrent indexing across
  runs. Existing per-file byte, filesystem, sensitivity, cancellation and replay
  boundaries remain in force; broader resource-envelope acceptance is pending.
- Add46frozen tests:12public single/aggregate over-budget cases;12exact/spare
  capacity controls retaining hidden-tail symbols and search;3actual decoded
  snapshot cases ignoring cached size/display metadata;3sensitive/nonsemantic
  exclusions;2partial-semantic-publication/invocation-isolation cases;14default,
  startup and direct-call configuration cases. Fixtures cover UTF8/16/32 BOMs,
  supplementary Unicode and both C# extension cases; original bytes are checked.
  The new option/default was scaffolded before the red run, but the analyzer was
  byte-identical to503. Red213=192pass/21fail: every expected failure reached
  the call and observed that no exception was thrown. Final and repeat213pass
  each. The same test file is byte-identical across red/final/repeat/full runs.
- Strict locked restore with `--force`, Release build, full format,19applicable
  Gates and23project direct/transitive NuGet vulnerability audit passed; zero
  vulnerable rows. FullUnit5993=5974pass/14fail/5skip. Unchanged selected
  Integration1429=909pass/520skip. Raw outcome/error-message multisets exactly
  match503plus46newpassing cases. No existing failure/skip was removed or
  suppressed. All23lockfiles, protected files and the Replay tuple are unchanged.
-29validation command records precede this documentation update. The unchanged
  v1 diagnostic projection matches rawTRX hashes, lengths and result multiplicities;
  parentSHA/504/1 are synthetic local coordinates, not hosted checkpoint authority.
  Upstream Roslyn ParseText/compilation source was consulted over verified HTTPS
  at2026-09-07T23:49:16+00:00; URL/time/length/hash/excerpts are outside the checkout.
- Hosted503run34170903166/attempt1 remains in_progress at
  2026-09-07T23:51:22.080833+00:00, including mandatory SQL tests. Earlier501/502
  observations06/04 also confirm existing mandatory jobs in_progress and failed
  CodeQL. This change does not explain or fix their prior SQL/diagnostic/custody,
  disabled code-scanning, historical allocation or WindowsTLS failures. No SQL
  CHECK normalization was guessed and no job was restarted or setting changed.

Post-document Gates and reviewed source-only new-branch storage are recorded
separately. No CRM/mainAPI/Node integration, protected/denied scope, release,
signing/deploy, merge/main mutation or duplicate local source snapshot. Generated
output remains in the existing classified archive. Goal active/incomplete.
**repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round503

Verification observed 2026-09-07T23:39:33.123412+00:00. This revision hardens optional project
XML dependency indexing. The previous XDocument.Parse call admitted internal DTD
entity expansion and DTD default attributes into dependency descriptors. XML
parse failures also copied repository-controlled names into INDEX002 diagnostics.
The reproductions use small synthetic fixtures only: no real credential, external
resource access, production attack or unbounded amplification was exercised.

- Parse the already-admitted project text through an explicit XmlReader with
  DtdProcessing.Prohibit, null XmlResolver, and a source-length character budget.
  Reject DTD-derived descriptors with the existing Warning/INDEX002 structure and
  a fixed diagnostic message, without copying exception text. Independent valid
  sibling projects still receive descriptors; ordinary raw source indexing is
  unchanged. This is a dependency-graph admission boundary, not MSBuild execution
  or a promise to remove all untrusted project text from model context.
- Explicitly preserve the previous ordinary-whitespace behavior with
  IgnoreWhitespace=true, including xml:space='preserve'. Ordinary XML declarations,
  namespaces, predefined entities, comments/CDATA and project references retain
  their tested semantics. No existing path, sensitive-content or replay rule is
  relaxed. Consulted upstream .NET XML implementation and Microsoft CA3075 over
  verified HTTPS; URL/time/hash/excerpt evidence is outside the checkout.
- Add37tests:16DTD/encoding/extension negatives,6malformed-name diagnostic cases,
  10ordinary-XML controls,2independent-sibling cases and3whitespace compatibility
  cases. Initial security red was116=92pass/24fail; all16DTD cases reached actual
  public indexing and admitted descriptors, and all6malformed cases reflected the
  synthetic name. The initial34-test source file is byte-identical across every
  subsequent run; no old test or assertion was removed or weakened.
- Review caught a whitespace compatibility change in the first candidate before
  upload. Three separately frozen additive tests produced119=117pass/2fail; the
  correction is the explicit IgnoreWhitespace setting, not an expectation change.
  Final and repeat focused runs are119pass each. The earlier candidate evidence
  is retained and explicitly superseded; reviewed-final is the final validation.
- Final strict locked restore with --force, Release build, full format,19applicable
  Gates and23project direct/transitive NuGet audit passed (zero vulnerable rows).
  Full Unit5947=5928pass/14fail/5skip; unchanged selected Integration1429=909pass/
  520skip. Raw test-name/outcome/error-message multisets exactly match502 plus37new
  passes. This is no new observed regression in that selection, not full-suite
  acceptance: the14inherited failures and all prior unresolved gaps remain open.
- All23lockfiles, protected catalog/formatter files and Replay tuple are unchanged.
  Final29command records include only the intended compatibility red and inherited
  full-suite failure as nonzero exits. Unchanged v1 diagnostic projection matches
  rawTRX hashes, lengths and result multiplicities. Its parentSHA/503/1 coordinates
  are synthetic local provenance, not hosted checkpoint acceptance. Earlier29
  candidate records and both red reproductions remain available, not overwritten.
- Hosted502run34169626895/attempt1 was still in_progress at
  2026-09-07T23:36:38.199954+00:00; hosted501run34168659255/attempt1 was in_progress
  at2026-09-07T23:31:25.771993+00:00. This change does not repair or explain prior
  mandatory SQL, diagnostic/custody upload, disabled CodeQL, allocation or TLS
  failures. No SQL normalization was guessed without actual serialized definitions.

Post-document Gates and reviewed source-only nondefault-branch storage are recorded
separately. No CRM/main-API/Node integration, protected/denied scope, workflow
restart/settings change, merge/main mutation, release/signing or deployment.
One active checkout only; generated output remains in the classified archive.
Goal remains active/incomplete. **repository/local contract NOT passed; live
production acceptance pending**.

## Previous local verification: round502

Verification observed 2026-09-07T23:16:38.266063+00:00. This revision closes a
reproduced private-key content admission gap, not an observed real-secret leak.
The previous heuristic recognized `privatekey` without a space; standard private
key armor contains `PRIVATE KEY`. In ordinary readable filenames, synthetic key
markers could therefore pass file reads, indexing/semantic planner context, and
edit/diff admission. Existing sensitive filename and extension rules did not
cover those ordinary filenames.

- Extend only the shared content marker list with private-key label suffixes,
  including PGP private-key blocks. Recognize algorithm/encryption variants,
  case variants, and BEGIN/END-only fragments without requiring valid base64,
  key parsing, or a sensitive extension. No regex or new content-size budget is
  introduced; all existing markers, fixed denial messages, and fail-closed callers
  remain intact. Public-key/certificate armor and ordinary documentation retain
  their existing behavior. This remains a heuristic, not comprehensive credential
  detection, and does not promise detection of arbitrarily encoded secrets.
- Consulted the upstream Gitleaks private-key rule and RFC7468 over normal verified
  HTTPS at 2026-09-07T23:11:10+00:00. Stored URL, observed time, byte length,
  SHA-256 and relevant label lines outside the checkout. No upstream code was
  executed and no sample private-key bodies were copied into fixtures.
- Add147cases without removing or weakening existing tests:84actual FileTool
  read/hash/search cases (7labels x BEGIN/END x6UTF8/16/32/BOM forms),7public-armor
  and documentation controls,14semantic-index/planner cases, and42Developer
  original/prospective edit cases. Tests use only synthetic non-key canaries.
  The pre-fix run was342=202pass/140fail; all84FileTool negatives reached the
  public read method and failed because it returned instead of denying access.
  Final and repeat were342pass each. Reviewed tests are byte-identical across
  red, final, repeat and full validation.
- Strict locked restore with `--force`, Release build, full format,19applicable
  repository Gates and23project direct/transitive NuGet vulnerability audit
  passed; audit returned zero vulnerable rows. Full Unit5910=5891pass/14fail/5skip.
  Unchanged selected Integration1429=909pass/520skip. Raw test-name/outcome/error
  multisets exactly match501 plus147new passing cases; no new observed regression
  in this selection. All23lockfiles, protected catalog/formatter files and Replay
  tuple are unchanged. The14inherited Unit failures are not accepted or suppressed.
-29validation command records precede this documentation update. The unchanged v1
  diagnostics projection matches rawTRX hashes, lengths and result multiplicities.
  Its parentSHA/502/1 coordinates are synthetic local provenance, not a GitHub
  run, checkpoint acceptance, or production evidence. Post-document Gates and
  reviewed source-only upload are recorded separately in the generated archive.
- Hosted501run34168659255/attempt1 was still in_progress when independently
  observed at2026-09-07T23:13:48.125563+00:00. This privacy fix does not resolve
  earlier hosted mandatory SQL, diagnostic/custody upload or disabled CodeQL
  failures. The denied/parked scopes, historical allocation failures, Windows
  TLS failures and other broader validation gaps remain unresolved. No SQL CHECK
  cause is inferred without actual definitions; no settings or transport bypass.

No CRM/main-API/Node integration work, release/signing/deployment, workflow
mutation or dispatch/rerun/cancel, permission change, merge or force-push. Keep
one active checkout plus Git metadata and all generated output in the existing
classified archive; do not create source snapshots or delete user files.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round501

This development revision moves the existing checkout and .NET setup Actions to
reviewed immutable commits whose official metadata declares native Node24. It
responds to the actual hosted497 warning about Node20 Actions being forced onto
Node24; it does not establish successful hosted execution or fix unrelated CI
failures. Official release and pinned-file metadata was observed at
2026-09-07T22:42:36.473896+00:00 and subsequently checked locally against Git blob
identities, byte lengths and SHA-256 digests. No upstream action code was run
locally to obtain this evidence.

- `actions/checkout` v7.0.1 (published 2026-07-20):
  `3d3c42e5aac5ba805825da76410c181273ba90b1`.
- `actions/setup-dotnet` v6.0.0 (published 2026-07-16):
  `a98b56852c35b8e3190ac28c8c2271da59106c68`.
- Six workflows contain exactly 15 checkout and 6 setup-dotnet calls. Reverse
  substitution reconstructs every parent workflow byte. No trigger, source ref,
  permission, environment, runner, credential setting, signing/release step or
  default-branch policy changed. The new checkout unsafe-PR opt-in and insecure
  Node-version opt-in remain absent. Release definitions were edited as source;
  no release, signing, attestation or deployment was dispatched.
- The official Node24 documentation requires runner >=2.327.1. Checkout's newer
  credential storage requires >=2.329.0 for authenticated Git from Docker
  container actions. These declared requirements and metadata are not live
  runner acceptance. Workflow credential-persistence controls remain unchanged.
- Ten existing validator/test consumers received only exact Action SHA-literal
  replacements. Derived bindings also needed one Trivy validator digest, four
  complete attestation-job digests, and the restricted signer-workflow policy
  digest. Each binds precisely the reviewed source, not an ignored mismatch.
  All other assertion, equality-check and validator bytes are unchanged. Verifier
  steps, authority checks, certificates and production-acceptance rules were not
  relaxed; no live evidence was signed or accepted under the revised binding.
- Six new actual-workflow regression cases assert exact immutable pins, expected
  call counts and absence of unsafe opt-ins. Initial red: 58=47passed/11failed;
  it also caught the Trivy validator digest dependency. After updating that exact
  digest, reviewed red: 58=48passed/10failed, including all six new cases and four
  migrated existing pin assertions. Initial final: 58=57passed/1failed, exposing
  complete attestation-job digest bindings. These failures are retained. After
  reviewed binding updates, final and repeat are both **58passed**. The new test
  file was byte-identical throughout; existing tests changed only expected
  immutable identity literals, never assertion logic or failure handling.
- Strict `--locked-mode --force` restore and Release build passed. Complete Unit:
  **5763=5744passed/14failed/5skipped**. Unchanged selected Integration:
  **1429=909passed/520skipped**. The exact test-name/outcome/error-message multiset
  equals round500 plus six new passing cases. No additional full-suite rerun was
  used to hide a failure. Historical allocation failures remain unresolved
  causally even though no new regression appeared in this run.
- Full format, 19 applicable Gates and five additional source contracts passed.
  Nine relevant Python mutation suites: **367=360passed/7skipped**. These skips
  are not passes, and this is not the full Python suite. This round did not run
  the native workflow-linter installer or actual Kubernetes cluster acceptance.
- Direct/transitive NuGet vulnerability audit covered all **23 projects**, with
  zero vulnerable rows; all **23 lockfiles**, protected files and Replay remain
  unchanged. Comparison verified 47 command records and 1275 final build inputs.
  Three post-document Gates and the source-upload review are separate checks.
  The unchanged v1 diagnostic export matches raw TRX hashes, lengths and result
  multiplicities. ParentSHA/501/1 is synthetic local provenance, not GitHub or
  checkpoint authority.

Hosted497 run34163852116/attempt1 was authoritatively observed completed/failure
at 2026-09-07T22:32:08.803600+00:00. Mandatory SQL tests, private-payload-free
diagnostic projection, Linux evaluation custody upload, CodeQL SARIF upload and
the aggregate production gate failed. CodeQL explicitly reported code scanning
not enabled for this repository; no settings or paid features were changed to
bypass it. The one bounded497 signed-log fetch failed without a TLS workaround,
so actual CHECK definitions remain unavailable. SQL admission was not modified
on guesses, denied diagnostic work was not reopened, and the unavailable494log
was not retried. A separate proposed replay-error privacy write was rejected
before process startup: no changes or tests from that scope occurred, no exploit
was demonstrated, and that scope remains parked without alternative execution.

The 14 inherited Unit failures, protected catalog/formatter issues, historical
495/498 allocation incidents, SQL permission/disk issues, earlier full Python
failures and 24 Windows TLS failures remain unresolved. GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR live acceptance is incomplete. A source push, successful
local contract subset or a diagnostic export cannot make production accepted.
Only CRM integration is paused; no CRM/main-API/Node integration was touched.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round500

Round500 removes proportional intermediate significand strings from count-only
canonical numeric normalization. The validated raw token is sliced into integer
and fractional spans. Leading and trailing zeros are trimmed across the decimal
point without constructing or trimming owned substring strings. Original fraction
length, significant-digit length and trailing-zero adjustment remain exact. Only
emission materializes the combined significant digits; counting uses their length.
The framework span-trimming implementation was checked against official
`dotnet/runtime` runtime10.0.11 sources, without adding packages or replacing the
serializer. All changes are confined to `CanonicalizeNumberCore`; exact reversal
reproduces the parent source bytes. Numeric thresholds, arbitrary-precision
exponent/carry/borrow behavior, output notation, public APIs, serializer options,
canonical validation, and Replay remain unchanged. There is no precision cutoff
or early size rejection that could hide a later invalid value.

Observed local verification at **2026-09-07T22:24:19.483709+00:00**:

- Strict `--locked-mode --force` restore and both Release builds passed. No
  `--force-evaluate` or lockfile regeneration was used.
- Meaningful red: **223 =207passed/16failed**. All failures were the new long-
  significand allocation cases; the inherited189tests and18new standalone controls
  passed. Every failing allocation case also checked exact public behavior before
  measuring allocation. The new test file was frozen before production edits.
- Focused final and identical repeat: **223passed**, including all34new cases:
  16allocation cases,12explicit notation/trimming vectors,4deterministic400case
  differential corpora and2late-duplicate fail-closed controls. Coverage includes
  exact public byte/string/hash/count boundaries, idempotence and caller input
  preservation. Existing tests, parallel settings and ceilings were not changed.
- The new allocation fixture is isolated from unrelated classes. Measurements
  exercise the actual count-only core and unchanged production traversal after
  four warm-ups. All16cases have identical final/repeat measurements. Examples
  below use100000repeated units per run (the split-wide shape contains two runs):

| Shape | Raw characters | Core before / after bytes | Traversal before / after bytes |
| --- | ---: | ---: | ---: |
| cross-point | 100012 | 600128 / 0 | 800176 / 200048 |
| fraction-leading | 100011 | 200128 / 40 | 400176 / 200088 |
| fraction-trailing | 100004 | 200096 / 0 | 400128 / 200032 |
| integer-fraction | 100003 | 600120 / 40 | 800152 / 200072 |
| integer-trailing | 100006 | 200120 / 40 | 400160 / 200080 |
| negative-wide | 100045 | 200024 / 0 | 400136 / 200112 |
| split-wide | 200012 | 1200104 / 0 | 1600152 / 400048 |
| zero | 100044 | 200024 / 0 | 400136 / 200112 |

  The core's fixed4096byte ceiling and traversal's raw-UTF16-plus8192byte ceiling
  were unchanged between red/final/repeat. Traversal still allocates `GetRawText`;
  public admission still fully serializes a DOM. These are warm synchronous
  managed-allocation results, **not total DTO/input/DOM/process, cold-pool, payload
  erasure or RSS bounds**. This does not establish the complete cause of previous
  allocation spikes or assert all concurrent-pressure cases are resolved.
- Complete Unit: **5757 =5738passed/14failed/5skipped**. Selected Integration:
  **1429 =909passed/520skipped**, with the exact inherited selection filter.
  All test-name/outcome/error-message multiplicities exactly equal499plus34new
  passing cases. No new observed regression, rerun merely to obtain green,
  relaxed threshold or reclassified skip is hidden in this comparison.
- Full format, **19applicable Gates**, and **23project direct/transitive NuGet
  vulnerability audit** passed with zero vulnerable rows. All23lockfiles and
  protected sources/tests are unchanged. Comparison verified29command records
  and1274build inputs. Three post-document Gates and source review are separate.
- Unchanged v1diagnostic export matches rawTRX hashes, byte lengths and result
  multiplicities. ParentSHA/500/1 is synthetic local provenance, not GitHub,
  checkpoint or production-acceptance authority.

The14inherited Unit failures and protected catalog/formatter problems remain.
The495negative-borrow allocation207912>204104 and498CJK allocation1024600>845343
historical failures remain unresolved causally despite their current pass; this
round does not claim those historical incidents fully resolved. SQL permission/
disk issues, earlier Python4324/84failures/243errors/46skips and24WindowsTLS
failures remain pending. No denied410/431/458/480/487/488 scope was reopened.

Authenticated hosted497run34163852116/attempt1 remained in_progress at
2026-09-07T22:21:55.284274+00:00 with1271blobs/modes matching19c8079. Hosted499run
34165909243/attempt1 remained in_progress at2026-09-07T22:22:03.361780+00:00 with
1273blobs/modes matching5aa83cf. Private main remained unchanged. Actual terminal
497CHECK diagnostics are still unavailable;493log's141AgentJobs and11conversation
CHECK mismatches remain unresolved. The494log remains unavailable after prior
safe failed fetches. No guessed CHECK normalization, TLS bypass, run cancellation,
rerun or CodeQL feature-setting change was made to bypass these gaps.

Source versions remain in the private GitHub repository on reviewed nondefault
branches; main is not merged or force-updated. Locally there is one active checkout
and Git metadata, not per-round snapshots, duplicate checkouts or ZIP/binary
version backups. Generated evidence remains in the existing classified
`F:\kakou-agent-generated-archive-20260902` archive. No user files were moved/deleted;
CRM/main-API/Node integration remains untouched. Source storage does not authorize
release, signing, deployment, workflow dispatch/rerun/cancel or settings changes.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round499

Round499 removes avoidable owned intermediate-DOM clones from canonical byte
serialization and bounded character admission. Both synchronous entry points now
use a lexically scoped `JsonSerializer.SerializeToDocument` and consume its
`RootElement` before disposal. Completed input documents are disposed on success,
size refusal and later canonical-validation errors. Public output remains an
independent byte array or string; no borrowed input element escapes.

Fresh inspection of the installed runtime10.0.11 official dotnet/runtime sources
corrects the initial implementation attribution: WriteElement calls JsonElement.Parse,
which delegates to JsonDocument.ParseValue and copies UTF8 input into an owned
unpooled array; it does not directly call RootElement.Clone. WriteDocument instead
returns a caller-owned document sharing the pooled serialization buffer. This
change uses the framework's existing API, not a custom serializer, allocator,
runtime patch or native/TLS workaround. Failures before a document is created
remain framework-owned; this does not claim pool-return or erasure guarantees
for a throwing converter before successful materialization. It still serializes
the complete input into a DOM and is **not a bounded DTO, cold-pool, aggregate-process,
private-payload-erasure or RSS contract**.

Only two call-site replacements change production. Their exact reversal reproduces
every byte of the parent CanonicalJsonV1.cs. Serializer options, canonical writers,
string/numeric normalization, converter behavior, getter count, public signatures,
version, fail-closed validation and Replay remain unchanged. No existing test or
allocation ceiling was changed. Protected sources, denied scopes, DDL, workflow
and CRM/main-API/Node integration remain untouched.

Observed local verification at **2026-09-07T22:05:22.701912+00:00**:

- Strict `--locked-mode --force` restore and both Release builds passed; no
  `--force-evaluate` or lockfile regeneration was used.
- Meaningful red: **189 =179passed/10failed**. All failures were new: eight
  allocation guards detected the retained DOM copy and two lexical-disposal
  source bindings failed. All166inherited scoped tests and13new compatibility
  controls passed. The new test bytes were frozen before production edits.
- Focused final and identical repeat: **189passed**, including all23new cases.
  New tests cover eight measured allocations, two source lifetime guards, three
  independent-output/reuse checks, four once-only-getter entry paths, five failure
  type/message controls and caller-owned JsonDocument preservation. Existing
  oracle/differential/Unicode/numeric/rejection controls remain intact.
- New allocation measurements are isolated only from unrelated xUnit classes;
  existing parallel tests/settings remain unchanged. Each measures one synchronous
  call after four warm-ups, excludes input/oracle/assertion allocations, and keeps
  the decoded-UTF16-plus65536byte ceiling unchanged between red/final/repeat.
  Final and repeat allocations match exactly in all eight cases:

| Input / repeated units | Before bytes | After bytes | Ceiling bytes |
| --- | ---: | ---: | ---: |
| ASCII /100000 |300192|200176|265536|
| ASCII /300000 |900192|600176|665536|
| CJK /100000 |500288|200272|265536|
| CJK /300000 |1500288|600272|665536|
| HTML-sensitive /100000 |800192|200176|265536|
| HTML-sensitive /300000 |2400192|600176|665536|
| Supplementary /100000 |1600288|400272|465536|
| Supplementary /300000 |4800288|1200272|1265536|

- Complete Unit: **5723 =5704passed/14failed/5skipped**. Selected Integration:
  **1429 =909passed/520skipped** with the exact inherited selection filter.
  Apart from23new passing tests and the previously failed498CJK allocation case
  now passing, all test-name/outcome/error-message multiplicities match498.
  Full exact inheritance is false because that outcome changed; no new regression
  is observed in this selected scope. No tests were retried merely to obtain green
  and no skip was reclassified.
- Full-solution format, **19applicable Gates** and **23project direct/transitive
  NuGet vulnerability audit** passed with zero vulnerable rows. All23lockfiles and
  Replay are unchanged. Comparison verified29command records and1273workspace
  inputs. Three post-document Gates and source-upload review are separate.
- Unchanged v1diagnostic export matches rawTRX hashes, byte lengths and result
  multiplicities. ParentSHA/499/1 is synthetic local provenance, not GitHub,
  checkpoint or production-acceptance authority.

The498full-run CJK allocation failure1024600>845343 did not recur here. Its original
failure and failed comparator remain preserved: this case passing in one full run,
and controlled evidence of reduced DOM-copy allocations, do **not** establish the
complete cause of the previous spike or prove all cold-pool/concurrent-pressure
cases resolved. The495negative-borrow allocation failure207912>204104 also remains
unresolved; this change does not modify numeric normalization. Inherited14Unit
failures, protected catalog/formatter problems, SQL permission/disk issues, earlier
Python4324/84failures/243errors/46skips and24WindowsTLS failures remain pending.

Authenticated hosted497run34163852116/attempt1 remained in_progress at
2026-09-07T22:04:56.525046+00:00; its1271blobs/modes matched pinned19c8079 and private
main remained unchanged. Hosted498run34164744085/attempt1 was in_progress at
2026-09-07T21:56:06.268323+00:00 with1272blobs/modes matching2ac04a2. These are dated
observations, not terminal acceptance. Actual497CHECK diagnostics are not yet
available; the493log's141AgentJobs and11conversation definition errors remain
unresolved. The494log remains unavailable after its two safe failed fetches;
no new log/test counts or response cause are inferred. No CHECK normalizer,
transport, hosted run or CodeQL feature setting was changed to bypass these gaps.

Versions remain in the private GitHub repository on reviewed nondefault branches;
main is not merged or force-updated. One active checkout and Git metadata are used
locally, with no per-round source snapshots, duplicate checkouts or binary/ZIP
version backups. Generated evidence stays under the existing classified
`F:\kakou-agent-generated-archive-20260902` root. No user files were moved/deleted.
No release, signing, deployment, workflow dispatch/rerun/cancel or repository
settings/permission change is authorized by this source checkpoint.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round498

Round498 rejects **replication-exempt conversation CHECK constraints** during
startup. The existing resource-owner and generic CHECK validators now append
`cc.is_not_for_replication` to their queries at ordinal3 and aggregate an explicit
`must apply during replication` refusal when it is true. The generic validator
covers both idempotency-pair and idempotency-hash-format constraints: two validator
sites cover three constraints. This strengthens admission; it does not modify
DDL or repair incompatible SQL definitions.

Original ordinals0/1/2, missing/disabled/untrusted guards, canonical constants,
normalization, diagnostic suffixes, fixed/parameterized routing and startup error
aggregation remain unchanged. Reversing the eight reviewed literal edits
independently reconstructed every original production byte. All existing tests,
protected files, denied scopes, CRM/main-API/Node integration and Replay are
unchanged. Microsoft Learn's `sys.check_constraints` documentation confirms
`is_not_for_replication` is the distinct metadata bit for the NOT FOR REPLICATION
option; direct page retrieval succeeded after empty search responses. This
reference is not live SQL validation evidence.

Observed local verification at **2026-09-07T21:51:25.691515+00:00**:

- Strict `--locked-mode --force` restore and both Release builds passed. No
  `--force-evaluate` or lockfile regeneration was used.
- Meaningful red: **84 =76passed/3failed/5skipped**. All three failures were new
  replication-bit/refusal assertions; four other new controls already passed.
  Reviewed new test bytes were frozen before the production fix.
- Focused final and identical repeat: **84 =79passed/5skipped**. New local coverage
  is seven passing cases: three metadata/refusal bindings, three exact canonical/
  trust/missing/diagnostic/routing controls and one startup aggregation control.
- Complete Unit: **5700 =5680passed/15failed/5skipped**. Selected Integration:
  **1429 =909passed/520skipped**, using the unchanged inherited selection filter.
  The initial exact result comparator **FAILED**: one additional Unit allocation
  failure compared with round497 is retained below. All other test-name/outcome/
  error-message multiplicities match round497 plus seven new passing local cases
  and one configuredSQL skip. Full outcome equivalence is explicitly **false**.
  No tests were rerun to obtain green, no allocation threshold or test was changed,
  and no failing result or skip was reclassified.
- New configuredSQL coverage declares three actual NOT FOR REPLICATION catalog
  mutations, six public-startup refusal attempts, and exact metadata/error-multiset/
  row-count restoration in an isolated test database. **It did not execute locally**.
  It preserves inherited definition errors and is not fresh-schema startup or
  actual replication-agent acceptance.
- Full-solution formatting, **19applicable Gates** and a **23project direct/transitive
  NuGet vulnerability audit** passed with zero vulnerable rows. All23lockfiles and
  Replay remain unchanged. Comparison verified29command records and1272workspace
  inputs. Three post-document Gates and source-upload review are separate.
- Unchanged v1diagnostic export matches rawTRX hashes, lengths and result
  multiplicities, including the additional failure. ParentSHA/498/1 is synthetic
  local provenance, not GitHub/checkpoint/production-acceptance authority.

Additional unresolved failure observed in this complete run:

```text
CodingAgent.UnitTests.ActionJournal.CanonicalJsonBoundedSerializationTests.
RejectedOutputAvoidsCanonicalArrayAndStringAllocation(kind: "cjk", length: 100000)
Rejected canonical output allocated 1024600; ceiling=845343; legacy=1300528.
```

Its causal relationship to this small SQL metadata change has not been established;
it is not dismissed as noise or claimed fixed. The original failed comparison is
preserved. The revised evidence comparator explicitly records this delta rather
than reporting an unchanged full suite. A plan-writer NameError was also retained
as a tooling error, not a Gate result; no production/test file was changed by it.
The earlier round495 negative-borrow allocation failure207912>204104 remains
unresolved even though it did not recur here. The inherited14Unit failures,
protected formatter/catalog failures, SQL permission/disk issues, original Python
4324/84failures/243errors/46skips and24WindowsTLS failures remain pending.

Authenticated hosted494run34160242393/attempt1, head
bc4715cdd867bbcdbeaa2228e5e21ff5cae4f456, is completed/failure; mandatory job
101860291400 failed. Its job log was unavailable after two bounded, verified-TLS
signed-blob fetch attempts. No local job log or independently verified rawTRX was
obtained, and no response status/cause or individual test results are inferred.
No transport workaround, run restart, workflow rerun or cancellation occurred.

At2026-09-07T21:51:39.849136+00:00, hosted497run34163852116/attempt1 was still
in_progress. Its1271source blobs/modes matched19c807935b781a7999e18344fc1f15858f40c376,
private repository identity was verified and main remained unchanged. Its new
CHECK diagnostics were not yet available. The earlier493log's141AgentJobs and
11conversation definition errors remain unresolved; no guessed normalization
relaxation was made. Prior hosted failures and CodeQL feature acceptance remain
pending. This section makes no hosted498CI success claim.

Versions use the private GitHub repository on reviewed nondefault development
branches; main is not merged or force-updated. Locally there is one active checkout
plus Git metadata, not per-round source snapshots, duplicate checkouts, ZIPs or
binary version backups. Generated evidence remains under the existing classified
`F:\kakou-agent-generated-archive-20260902` root. No user files were moved or deleted.
No release, signing, deployment, workflow dispatch/rerun/cancel or repository
settings/permission change is authorized by this source checkpoint.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round497

Round497 adds **bounded, non-SQL CHECK-definition mismatch diagnostics** at eight
existing rejection sites covering six AgentJobs and three conversation checks.
Existing error prefixes are retained. The suffix contains only SHA256 digests of
already-normalized strings, UTF16 lengths and a one-based ordinal first-difference
position (zero when equal). It is invariant-culture, single-line ASCII under320
characters; SQL text, literals, comments and differing characters are never echoed.
The helper reuses the existing bounded Utf8ContentHash implementation. Its scan and
hashing remain linear in input length, with bounded auxiliary hash storage. This
is not a claim that the unchanged normalizer has bounded auxiliary allocation;
normalization is repeated only on the existing mismatch path.

Only diagnostic suffixes change in the two existing production files. Removing
these exact suffixes independently reconstructs every original byte. Rejection
expressions, canonical constants, catalog queries/read ordinals, disabled/trusted/
replication checks, startup refusal, DDL, existing tests, protected sources and
Replay remain unchanged. Diagnostics are not equality or acceptance authority:
malformed UTF16 strings can have the same fallback UTF8 hash and still differ
ordinally. No normalizer relaxation or guessed SQL serialization fix is included.

Observed local verification at **2026-09-07T21:37:41.359614+00:00**:

- Strict `--locked-mode --force` restore and both Release builds passed. No
  `--force-evaluate` or lockfile regeneration was used.
- Meaningful red: **76 =47passed/25failed/4skipped**. All25failures were new
  assertions for missing diagnostics; the50inherited scoped cases remained
 47passed/3skipped. Reviewed new test bytes were frozen before production edits.
- Focused final and identical repeat: **76 =72passed/4skipped**. The25new local
  cases cover nine exact source/canonical bindings, independent hashes/ordinal
  positions, empty/equal/prefix/case distinctions, Unicode/surrogate boundaries,
  UTF8 fallback, private million-character SQL, culture invariance, null rejection
  and a32768byte auxiliary-allocation ceiling on preallocated million-character
  inputs. These are helper-local bounds, not a general SQL startup memory bound.
- Complete Unit: **5700 =5681passed/14failed/5skipped**. Selected Integration:
  **1421 =902passed/519skipped**. Exact test-name/outcome/error-message multiplicities
  equal round496 plus25new passing local cases and one configuredSQL skip, with
  the identical inherited selection filter. No failure/skip was reclassified.
- The new configuredSQL fact declares nine isolated constraint mutations, actual
  catalog/private-validator checks, eighteen public-startup refusal attempts and
  restoration of original catalog metadata/error multiplicities. **It did not
  execute locally**. It does not assert that an otherwise incompatible fresh
  schema is accepted. Existing configuredSQL skips remain skips.
- Full-solution formatting, **19applicable Gates** and **23project direct/transitive
  NuGet vulnerability audit** passed with zero vulnerable rows. All23lockfiles and
  Replay remain unchanged. Independent comparison checked29command records and
  all1271workspace inputs. Three post-document Gates/upload review are separate.
- Unchanged v1diagnostic export matches rawTRX hashes, byte lengths and result
  multiplicities. ParentSHA/497/1 is synthetic local provenance, not GitHub
  provenance, checkpoint evidence or production acceptance authority.

Authenticated terminal hosted493run34159077190/attempt1, head
f527ca685c6f703651600dda8cfe9e820bc13f89, mandatory job101856919928, remains a failure:
Unit5702=5683passed/15failed/4skipped; Integration5170=4728passed/435failed/7skipped.
Its raw log is2402371bytes, SHA256
`802ec663092d7cd51403274b1a8d290703525acde31916773a8216327d3a256a`.
It contains141AgentJobs CHECK mismatch errors and11conversation CHECK mismatch
errors; the earlier492observation had142job errors, not the same evidence. Actual
serialized CHECK definitions have not been retrieved. **This diagnostic change
does not resolve those141+11hosted errors**. Hosted rawTRX was not independently
downloaded/hashed; logs and artifact inventory are diagnostic observations only.

Round495negative-borrow/100000 allocation207912>204104 remains preserved and
unresolved, despite not reproducing here. Inherited14local Unit failures, hosted
protected formatter/catalog issues, SQL serialization/permissions/disk failures,
prior fullPython4324/84failures/243errors/46skips and24WindowsTLS failures remain
open. FullPython/TLS/configuredSQL were not rerun here. No denied410/431/458/480/
487/488scope, formatter/checkpoint/exporter behavior, CRM or Node integration was
changed. No native/TLS/certificate/plaintext workaround or permission broadening.

Read-only inspection retained a nonexistent ConversationStore path lookup and a
canonical-extraction parser failure; corrected inspection used ConversationMemory
and actual method declarations. An initial guarded suffix matcher found zero
sites and stopped before changing either existing production file; the corrected
matcher verified all eight and reconstructed original bytes. These are tooling
errors, not red-test evidence. Microsoft web-tool searches returned no usable
source; no official retrieval evidence or citation is invented.

Source versions remain on reviewed nondefault branches of the private GitHub
repository; one active checkout plus Git metadata remains locally. No user file
was moved/deleted, no per-round source copy or duplicate checkout was made, and
all generated output stays in the existing classified archive. No force-push,
merge, release, signing, deployment, workflow dispatch/rerun/cancel or repository
settings change occurred. A source push is not hosted CI or production acceptance.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Previous local verification: round496

Round496 completes the remaining **four positive leased-root fixture wrappers**
for DeveloperSessionCheckpoint, WorkspaceCheckpoint, DeveloperSessionStep and
ActionJournalSchemaValidator. They now delegate to the existing shared seed with
explicit `AgentResourceOwner.LocalDevelopment`, their original120second timeout,
default five-minute SQL-time lease and the already-corrected attempt1root payload.
Each wrapper has one internal foundation/approval caller and no alternate-owner
fixture binding. The separate legacy AgentJobStore status-migration fixture is
not changed. This is test-fixture admission, **not checkpoint implementation or
production authorization changes**.

Only four wrapper bodies and two required imports change. The existing root
admission test adds four classes to each of its local and configuredSQL theories;
all existing cases and assertions are unchanged. Removing these additions and
reversing each exact wrapper replacement reconstructs every parent file byte.
Shared helper, production, DDL, workflows, protected sources and Replay stay
unchanged. Reviewed test bytes were frozen before the meaningful red execution.

Observed local verification at **2026-09-07T21:17:14Z**:

- Strict `--locked-mode --force` restore and both Release builds passed; no
  `--force-evaluate` or lockfile regeneration was used.
- Meaningful red: **27 = 21 passed / 4 failed / 2 skipped**, with exactly the four
  newly covered legacy wrapper bindings failing. Final and repeated focused runs
  were both **27 = 25 passed / 2 skipped**, with identical result multisets.
- Complete Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Selected Integration:
  **1395 = 877 passed / 518 skipped**. Exact test-name/outcome/error-message
  multiplicities equal round495's complete unchanged-code repeat plus four new
  passing local cases, with the identical selection filter. This is not the full
  Integration suite. No inherited failure or skip was removed or reclassified.
- The configuredSQL theory now declares six actual-wrapper cases, including four
  new cases and twenty additional invalid-payload updates expected to fail547
  without row changes. **None executed locally**. Unconfigured theories are
  reported as single skips, not as executed data cases or database acceptance.
- Full-solution formatting and **19 applicable repository Gates** passed. All
  **23 projects** passed direct/transitive NuGet vulnerability audit with zero
  vulnerable rows. All23lockfiles and the Replay tuple are unchanged.
- Independent comparison verified29command records, all1269workspace inputs
  against the reviewed build, exact reversible patch scope and unchanged test
  assertions. The unchanged v1 diagnostic export matches rawTRX hashes, lengths
  and result multiplicities. ParentSHA/496/1 is synthetic local provenance, not
  GitHub provenance or checkpoint/acceptance authority. Three post-document Gates
  and the source-only upload review are recorded separately.

Authenticated terminal hosted492run34157671571/attempt1, head
40f59434f584e9e3f3f3182cb4af9ce5b99acec7, mandatory job101852761253, supplied the
failure evidence: Unit5702=5683pass/15fail/4skip; Integration5139=
4700pass/432fail/7skip. Its bounded TLS-verified raw log is2395929bytes with SHA256
`ddeb5449d59b66c2603bc9970d196a97c26b4b65f6251801d4d2cd24bbf84c15`.
The selected owner-NULL failures are24+13+4+3=44. **Current hosted execution has not
proved these44failures resolved**. Hosted rawTRX was not independently downloaded
or hashed. An initial read-only log parser incorrectly stripped leading spaces
and yielded zero blocks; its empty output is retained but not evidence. The
corrected parser recovered447blocks, including these44failures.

Round495's separate negative-borrow/100000 allocation failure, **207912 bytes
against204104**, remains preserved and unresolved; its absence in this run does
not fix or dismiss it. The14local Unit failures, hosted protected formatter,
CHECK serialization mismatches, cryptographic impersonation, conversation
constraints, earlier CTS aborts and disk exhaustion remain open. Inherited
fullPython4324/84failures/243errors/46skips and24WindowsTLS failures were not rerun.
All denied scopes and CRM/main API/Node remain untouched. No normalization
loosening, permission broadening, TLS/native/certificate/plaintext workaround,
release/signing/deployment, workflow dispatch/rerun/cancel, force-push or settings
change occurred. Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR production
acceptance remains pending.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
Source versions belong on reviewed nondefault GitHub branches; generated output
remains in the existing classified archive. No user files were moved or deleted,
and no per-round source snapshots, duplicate checkouts or binary backups were
created. Only the single active checkout and Git metadata remain locally for
ongoing development.

## Previous local verification: round495

Round495 corrects **test-only SQL root-job fixture admission**, not a production
policy or CHECK definition. The shared owned-job seed still supplied `{}` even
though unchanged `CK_AgentJobs_RetryLineage` requires root attempt one and no
parent. It now supplies exactly `{"attempt":1}`. SourceIntegrationJournal and
DurableCommandApproval fixture wrappers now delegate to that helper with explicit
LocalDevelopment owner identity. Their original120second timeout, server times,
five-minute lease, job/lease/fencing parameters, status, cancellation and NULL
idempotency semantics remain. Only those wrapper bodies and required imports
change. Two old helper-test payload expectations were tightened before reviewed
red; every other existing assertion and production/DDL/workflow byte is unchanged.

New tests cover four payload/owner/duration combinations, both wrapper bindings,
and unchanged root CHECK requirements in create/upgrade paths. The configured
SQL theory invokes each real private wrapper against the complete production
schema. It verifies owner/lease/fence/status/cancellation/idempotency/root payload
and datetimeoffset bounds obtained from SQL Server, then attempts five illegal
root payload updates per wrapper. Every attempt must fail SQL547 naming
RetryLineage and leave the row unchanged. These **two configured cases and ten
rejection attempts did not execute locally**. The focused union has two explicit
skips, including the existing configured helper theory; neither is SQL acceptance.

Actual local verification independently compared at **2026-09-07T20:59:52Z**:

- Strict `--locked-mode --force` restore and Release builds passed without a
  compilation failure. Meaningful expected-red was **23 = 11 passed / 10 failed /
  2 skipped**: four old payload expectations, four semantic root-payload cases
  and both missing wrapper delegations failed as intended. Final and repeat were
  both **23 = 21 passed / 2 skipped**, with both reviewed test files byte-identical
  to their red versions.
- First full Unit run was **5700 = 5680 passed / 15 failed / 5 skipped**. Besides
  inherited14failures, negative-borrow/100000 numeric normalization allocated
  **207912 bytes against the unchanged204104-byte ceiling**. Failed rawTRX and
  diagnostic projection are retained. One complete same-selection repeat, with
  no code/threshold changes, was **5700 = 5681 passed / 14 failed / 5 skipped**.
  The extra allocation failure was not reproduced on that repeat; it is **not
  fixed, dismissed, or reclassified as passed**.
- Selected Integration was **1391 = 873 passed / 518 skipped** in both complete
  attempts. The exact test-name/outcome/error-message multiset of the complete
  repeat equals round494's selection plus eight new local cases. First Unit
  differs only by the recorded allocation failure. This is not the full
  Integration suite; no inherited result or skip was removed.
- Full-solution formatting and **19 applicable repository Gates** passed. All
  **23 projects** passed direct/transitive NuGet vulnerability audit with zero
  vulnerable rows. All23lockfiles, protected sources, production DDL and Replay
  are unchanged. No live HA/DR acceptance evidence was supplied.
- Independent comparison checked **31 command records**, all1269workspace
  inputs against the reviewed build, exact reversible helper/wrapper changes
  and the two precise old-test expectation edits. Both unchanged v1 diagnostic
  exports match rawTRX hashes, sizes and result multiplicities. ParentSHA/495/1
  and /2 are synthetic local coordinates, not GitHub provenance or checkpoint
  authority. Three final post-document Gates and source-only upload review are
  recorded separately. An initial document-heading assertion stopped before
  writing; three checks then ran against the old document. Those records are
  retained but are not final post-document evidence; final checks use new labels.

Authenticated terminal evidence for hosted491run34156161103/attempt1, head
1de0e1950ee3d666a18b2ae64a12ace74142e90b, was read in this round: Unit5702=
5683pass/15fail/4skip; Integration5123=4688pass/428fail/7skip. Mandatory-job log
and digest-verified v1 projection agree. ZIP digest was verified in memory;
no ZIP was retained or extracted. Hosted rawTRX was not independently downloaded
or hashed. The6SourceIntegrationJournal and9DurableCommandApproval owner failures
motivated this patch, but **current hosted execution has not proved those15
failures resolved**. Earlier shared-helper consumers also need current configured
SQL confirmation. At **2026-09-07T20:56:08Z**, hosted494run34160242393/attempt1 was
still in progress; all1268remote source blobs/modes and unchanged private main
were independently verified. That observation is not495acceptance.

Other deficient owners, actual CHECK serialization mismatches, cryptographic
impersonation and conversation constraints remain. Do not guess normalizations
or broaden permissions. The14local Unit failures, hosted protected formatter
failure, inherited fullPython4324/84failures/243errors/46skips and24WindowsTLS
failures remain; fullPython/TLS were not rerun. The new allocation observation,
earlier CTS aborts and hosted disk exhaustion also remain open. All denied scopes,
CRM/main API/Node and protected files are untouched. No TLS/native-loader/
certificate/plaintext workaround, release signing, deployment, workflow dispatch/
rerun/cancel, force-push or settings change occurred.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
This is a reviewed fixture correction and source-version storage, not production
acceptance. No user files were deleted or moved; no local source snapshots,
duplicate checkouts or binary backups were created. Generated output remains
in the existing classified archive.

## Previous local verification: round494

Round494 tightens **five AgentJobs CHECK startup admission paths**:
IdempotencyPair, ResourceOwner, RetryLineage, DeploymentRouteIdentity and
NextAttemptAt. Each now reads `is_not_for_replication` and independently rejects
replication exemption with `must apply during replication`. The additional catalog
bit is ordinal3; the existing definition stays at ordinal2. Enabled/trusted and
exact canonical-definition comparisons, missing-object behavior and error
aggregation are unchanged. Removing exactly the reviewed additions reconstructs
every original production-store byte. No DDL, normalizer, expected constraint
string, runtime authorization, workflow or existing test assertion changed.

New tests bind all five catalog queries, nullable flags, ordinal reads and refusal
branches; pin the five exact canonical strings and prior trust checks; and verify
startup wiring. One configured SQL fact declares **five mutation cycles and ten
startup rejection attempts**. It preserves the exact stored CHECK definition,
verifies enabled/trusted metadata and row counts, requires precisely one new
replication error while preserving the complete baseline error multiset, then
restores the original CHECK in finally and verifies restoration. Existing baseline
definition errors are not accepted or hidden. This real-SQL fact **did not execute
locally**; one explicit skip is not database acceptance.

Actual local verification, independently compared at **2026-09-07T20:38:20Z**:

- Initial test-only compilation failed with CS1061 for two IsKind calls. The
  missing Microsoft.CodeAnalysis import was added before executable tests ran;
  that initial failure remains recorded. Reviewed expected-red was **12 =
  6 passed / 5 failed / 1 skipped**, with all five intended missing-catalog-column
  assertions failing against unchanged production. Final and repeat were both
  **12 = 11 passed / 1 skipped**; test bytes match the reviewed-red version.
- Full Unit remains **5700 = 5681 passed / 14 failed / 5 skipped**. Selected
  Integration is **1383 = 866 passed / 517 skipped**. The exact multiset of
  test name, outcome and error message equals the inherited493 full selection
  plus the twelve new cases, including multiplicity. No inherited result was
  removed or reclassified, and the selection is not the complete Integration suite.
- Strict `--locked-mode --force` restore, Release build and full solution
  formatting verification passed. All **23 projects** passed the direct/transitive
  NuGet audit with zero vulnerable rows. All23lockfiles, protected sources and
  Replay are unchanged. **19 applicable repository Gates** passed; no live HA/DR
  acceptance evidence was supplied or inferred.
- Independent comparison verified **30 command records**, all1268workspace
  inputs against the reviewed build, exact reversible five-method production
  scope, unchanged DDL and the unchanged v1 diagnostic export against raw TRX
  hashes, lengths and result multiplicity. ParentSHA/494/1 is synthetic local
  diagnostic identity, not GitHub provenance or checkpoint authority. The three
  post-document Gates and source-only upload review are recorded separately.

Authenticated metadata observed at **2026-09-07T20:37:37Z** reports hosted491
run34156161103/attempt1 completed with failure and three artifacts; its terminal
logs and those artifacts were not inspected in this round. Hosted492
run34157671571 remained in progress with no artifacts. Their CodeQL jobs failed;
no repository settings were changed. Hosted493run34159077190 remained in progress
at20:35:19Z, when all1267remote source blobs/modes and unchanged main were verified.
These observations do not establish that494 or earlier changes passed hosted SQL.

Separate CHECK serialization mismatches, IMPERSONATE fixture errors, conversation
constraints, earlier CTS aborts and runner disk exhaustion remain unresolved.
The14local Unit failures, inherited fullPython4324/84failures/243errors/46skips and
24WindowsTLS failures remain; fullPython/TLS were not rerun. CRM/main API/Node
integration, all previously denied scopes and protected files are untouched.
No TLS/native-loader/certificate/plaintext workaround, release signing, deployment,
workflow dispatch/rerun/cancel, force-push or permissions/paid-feature change occurred.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
This is source-version storage and a stricter repository contract, not production
acceptance. Local version snapshots, duplicate checkouts and binary backups were
not created; generated evidence stays in the existing classified output archive.

## Previous local verification: round493

Round493 addresses a **production SQL legacy-upgrade compilation boundary**.
The authenticated hosted489 log records Invalid column name failures in
`Migration_IsIdempotentTrustedAndAcceptedByStartupValidator` after removing
historical receipt/command fields. Production SQL added nullable columns and
referenced them in the same executable batch. The reviewed correction inserts
exactly **three GO lines (nine bytes)** after the receipt, physical-writer and
command-envelope additions. Removing only those lines reconstructs every
original SQL byte. No validation/default/CHECK expression, transaction statement,
authorization policy, runtime implementation, existing assertion or timeout is
changed. All **20 nullable declarations and four trusted CHECK contracts** remain;
historical provenance is not invented or backfilled.

New regression coverage verifies the three compile boundaries, all 20 exact
nullable types/sizes/collations without defaults or DML backfill, and existing
invalid-data rejection/trust requirements. Seven configured SQL rows additionally
exercise three full-schema legacy variants with complete migration twice and
ActionJournal startup, exact production migration bytes with unchanged historical
rows/NULLs, and invalid receipt/writer/command values rejected without rewriting
stored data. These seven rows **did not execute locally**: unavailable SQL appears
as three explicit skipped test cases, not successful database acceptance.

Actual local verification (completed 2026-09-07T20:19:41Z):

- Strict locked restore used `--locked-mode --force`, never `--force-evaluate`.
  Release build and full solution formatting verification passed. The initial
  test-only build hit xUnit2013 before test execution; collection Count equality
  was corrected to equivalent Assert.Single. That failure remains recorded.
- Reviewed tests against original SQL: **27 = 21 passed / 3 failed / 3 skipped**.
  Exactly the three intended batch rows failed. With only the three GO lines:
  **27 = 24 passed / 3 skipped**, twice, with tests byte-identical to reviewed red.
- The prechange all-SQL-named baseline was **1211 = 699 passed / 512 skipped**.
  Expanded selected integration is **1371 = 855 passed / 516 skipped**. Full Unit
  remains **5700 = 5681 passed / 14 failed / 5 skipped**. Exact test-name/outcome/
  error-message multisets match the union of inherited492, prechange SQL baseline
  and new focused coverage; no inherited failure is hidden by changed selection.
- All **23 projects** were audited for direct and transitive NuGet vulnerabilities:
  zero vulnerable rows. All 23 lockfiles, protected sources and Replay are unchanged.
  **19 applicable repository Gates** passed, including SQL deadlock observability
  and SQL HA/DR repository contracts. No live HA/DR evidence was supplied.
- Independent comparison verified **31 command records**, 1267 source inputs,
  exact nine-byte SQL scope, raw TRX hashes/lengths/result multiplicity and the
  unchanged v1 diagnostic projection. Projection coordinates parentSHA/493/1 are
  **synthetic local diagnostics**, not GitHub provenance or checkpoint authority.
  Post-document Gates and source-only upload review are recorded separately.

At the authenticated observation **2026-09-07T20:17:35Z**, hosted491 run34156161103
and hosted492 run34157671571 (attempt1) still had mandatory validation in progress
and no artifacts. Their CodeQL jobs failed with annotations that code scanning
is not enabled. Hosted490 terminal runner disk exhaustion is independently
recorded; fixture file-growth changes have not established resource recovery.
Current SQL behavior and the earlier owner-seed fixes still need hosted proof.
Separate decision/retry CHECK serialization mismatches, conversation constraints,
IMPERSONATE fixture errors, earlier CTS aborts, the 14 local Unit failures,
inherited full-Python failures/errors and Windows TLS failures remain unresolved.
No denied scope, permissions/settings, paid feature, native loader, certificate,
TLS or plaintext workaround was used. CRM/main API/Node integration was untouched.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
No production release, signing, deployment or live acceptance is authorized or
established by storing this source revision on a nondefault branch.

## Previous local verification: round492

Round492 corrects **test-only SQL job seeds in three existing classes**:
ActionJournal, DurableOperationStore and LlmOperationStore. Hosted489 terminal
console and digest-verified diagnostic results establish **81 fixture-insertion
failures (27/28/26)** because required TenantIdSha256 was omitted. All three seed
helpers also omitted PrincipalIdSha256. The production NOT NULL canonical owner
columns are correct and unchanged; this patch does not introduce owner defaults,
relax constraints or establish that the substantive hosted assertions now pass.

A shared test helper requires an explicit AgentResourceOwner and binds both
owner digests as separate Char(64) parameters. The three wrappers explicitly
choose LocalDevelopment. Original signatures, existing assertions, parameterized
lease identity, fence/status/payload/idempotency values, server timestamps and
millisecond-versus-five-minute expiry arithmetic are preserved. Command timeouts
remain exactly **60/120/60 seconds**. The initial planning assumption that all
three used120seconds was caught before any existing wrapper changed; the reviewed
red added a required positive timeout and rejection tests. No production, CRM,
main API, Node integration, schema, workflow, protected or previously denied
implementation changed.

Validation on the existing Windows host:

- Initial expected-red **13 = 4 passed / 8 failed / 1 skipped**; after correcting
  the timeout assumption, reviewed expected-red **15 = 6 passed / 8 failed /
  1 skipped**. Final focused results are **15 = 14 passed / 1 skipped**, repeated
  identically. The tests are byte-identical to the reviewed-red version. They
  cover SQL/parameter contracts, explicit independent owners, hostile lease-owner
  parameterization, missing identities, overflow, finite timeouts and all three
  source wrappers. Two declared configured-SQL rows check persisted values and
  SQL515 rejection of each NULL owner parameter with no rejected row persisted.
  Locally these appear as one explicit skip: **zero configured SQL rows ran**.
- Before rewiring, the original three-class baseline was **103 = 18 passed /
  85 skipped**. Final full Unit is **5700 = 5681 passed / 14 failed / 5 skipped**;
  selected Integration is **359 = 263 passed / 96 skipped**. Exact
  `(testName, outcome, error message)` multisets, including multiplicity, match
  inherited full Unit/242Integration plus the selected baseline and new rows,
  accounting for one overlapping schema test. Existing failures are not suppressed.
- Strict `--locked-mode --force` restore, zero-warning/error Release build,
  formatting,17applicable Gates and the23-project direct/transitive NuGet audit
  passed; zero vulnerable rows. Independent comparison verified30command records,
  all1266workspace inputs against the reviewed build,23unchanged lockfiles,
  protected hashes and the unchanged Replay tuple. The v1 diagnostic projection
  matches raw local TRX hashes, lengths and result multiplicities. ParentSHA/492/1
  coordinates are synthetic local diagnostics, not GitHub provenance or authority.

Hosted489 run **34152951173**, attempt1, mandatory job101838810154 finished with
failure at **2026-09-07T19:34:09Z**. Console and verified diagnostic totals agree:
Unit **5702 = 5683 passed / 15 failed / 4 skipped**; Integration **5092 =
4642 passed / 443 failed / 7 skipped**. Its new archive capability9/9 and archive
command52/52, trigger declaration30/30, trigger mismatch27/27 and fixture
isolation5/5 rows passed; concurrency was28=25passed/3failed. These are observations
of489, not evidence that later490/491/492changes passed. The report artifact ZIP
was digest-verified in memory; private raw TRX was not independently downloaded
and rehashed. Diagnostics remain non-authoritative.

**The81hosted seed failures are not declared resolved until current hosted
execution proves it.** The separate ExpectedReceiptSchemaVersion migration
failure, check-constraint serialization mismatches, IMPERSONATE setup errors and
other owner-omitting fixtures are outside this patch. Existing490/491mandatory
SQL remained pending at the latest pre-document read. Inherited14local catalog
failures, protected formatter-related hosted failure, earlier CTS aborts, disk
exhaustion, fullPython **4324 / 84 failures / 243 errors / 46 skips** and24WindowsTLS
failures remain unresolved; fullPython/TLS were not rerun here. Code-scanning
settings and all denied scopes remain untouched. No live production acceptance
or authorized release/signing/deployment occurred.

Source versions remain in GitHub via reviewed nondefault pushes, with one active
checkout plus Git metadata. Generated output stays in the existing classified
archive; no source snapshots, duplicate checkout, user-file deletion or move.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round491

Round491 changes **test-owned SSE HTTP clients**, not production API, telemetry,
CRM integration or native connection lifetime. The capacity and finalization
hostile-observer tests now use an explicit zero-response-drain client for every
stream, including follow-up streams. Existing HTTP/1 and HTTP/2, blocking/throwing
observer, terminal/disconnect, capacity, response, metric and two-second server
assertions are unchanged. Bootstrap clients only provide the Kestrel address.

The exact hosted483 errors for three SSE rows were gauge0-versus1 assertions
following response disposal. Installed-runtime tests confirm the default client
wait is two seconds; the earlier finalization test disabled draining only for its
first client. All12original rows nevertheless passed in the local baseline.
This removes a test-client timing precondition, **not a locally reproduced hosted
failure or demonstrated production permit-leak repair**. Two archive permission
rows also investigated failed during CREATE DATABASE/file expansion before any
permission validation; their names do not establish an authorization defect.

Validation on the existing Windows host:

- Expected-red: **18 = 14 passed / 4 failed**, no skips. New coverage comprises
  one executable handler check, three wiring rows and two real plaintext loopback
  rows proving peer EOF/reset and ordinary-request reuse of the still-live client.
  The loopback server never completes the chunked response. No TLS, native-loader,
  global-install or connection-context workaround was added.
- On final reviewed bytes, **18/18 passed in three consecutive focused runs**:
  six new cases and12existing hostile-observer cases. Full Unit remains
  **5700 = 5681 passed / 14 failed / 5 skipped**. Selected Integration is
  **242 = 232 passed / 10 skipped**. The exact inherited full-Unit plus224-case
  Integration `(testName, outcome, error message)` multisets match490, including
  multiplicity. Full-suite failure exits remain failures.
- Strict `--locked-mode --force` restore, zero-warning/error Release build,
  final formatting,17applicable Gates and23-project direct/transitive NuGet
  vulnerability audit passed; zero vulnerable rows and23unchanged lockfiles.
  The initial formatting check failed on exactly4indentation spaces in a new
  catch filter; that record is retained. After correcting only those spaces,
  the reviewed build, focused/full suites and formatting were rerun. All1264
  source inputs matched the reviewed build before this status-only update.
  Post-document text, runtime-exclusion and Replay Gates are required before upload.
- Protected sources, all production/workflow/SQL bytes, and every existing
  concurrency assertion are unchanged. Replay remains
  `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.
  The unchanged v1 projection matches raw TRX hashes, lengths and outcome
  multiplicity. Its parentSHA/491/1 coordinates are **synthetic local diagnostics**,
  not hosted provenance or checkpoint/acceptance authority.

No configured SQL rows or collection disk footprint were measured locally.
Round490file-growth hosted acceptance, earlier SQL failures and disposed-CTS
aborts, inherited full Python4324/84failures/243errors/46skips and24WindowsTLS
failures remain unresolved. Existing489/490mandatory SQL jobs were still running
at the authenticated pre-upload observation; both CodeQL jobs failed with the
previously recorded code-scanning-not-enabled annotations. No run/settings actions,
permissions changes or paid-feature enablement were performed.

Source storage remains one checkout plus Git metadata, with generated evidence
in the existing classified archive and reviewed source-only nondefault pushes.
No local version copies, user-file deletion/movement, main-branch merge, signing,
release or deployment is authorized by this change.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round490

Round490 changes only **test-owned SQL database file growth**, not production SQL
or the fixture isolation/lifetime contract. The factory now registers ownership,
configures ROWS/LOG files in fixed **4MB growth increments**, and only then applies
the requested schema. Logical file names are discovered rather than assumed;
database targets must match the exact generated prefix plus GuidN, file-name
literals are escaped, and server metadata is read back. Configuration failures
propagate. The factory source change is one awaited call; the helper is test-only.
No SIZE/MAXSIZE, recovery model, system/model database settings, append-only guards,
early deletion, Reset publication, collection teardown or mandatory CI test
selection was changed. This reduces growth overshoot, **not total retained size**.

The collection retains old database generations through teardown. Inspection found
178 textual factory callsites in30files and50reset callsites in3files; these are
not dynamic invocation or database counts. The official CREATE DATABASE reference
was observed over verified HTTPS documenting model-derived initial allocation and
64MB default growth for current SQL Server. Actual collection footprint has not
been measured, so this change does not establish that runner disk exhaustion is
resolved or explain the earlier disposed-CTS crashes.

Validation on the existing Windows host:

- Reviewed expected-red: **23 = 21 passed / 1 assertion failure / 1 skipped**.
  The failing factory-order test specifically found the missing configuration
  call. After wiring it, the unchanged new helper/tests report **22 passed /
  1 skipped**. Combined with existing isolation tests: **27 = 25 passed / 2 skipped**.
  No SQL parser package or platform/global-install workaround was introduced.
- Three declared configured SQL cases cover empty schema, full schema, and a
  hostile renamed logical log file. They assert actual file growth, emit measured
  allocation, and compare system database settings. They are **one local theory
  skip, zero local SQL rows executed**, not measured footprint or SQL acceptance.
- Full Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Selected Integration:
  prior201 plus23new, **224 = 214 passed / 10 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets including multiplicity match489.
  Existing failure exits remain failures, not baseline exemptions.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, format
  and **17 Gates** passed. NuGet direct/transitive audit: **23 projects, zero
  vulnerable rows**, all23lockfiles unchanged. All1262reviewed build inputs matched
  before this status-only update; final Replay/runtime/text Gates follow it.
- Production sources, schema, tools, workflows, protected catalog/formatter/test
  hashes and Replay are byte-unchanged. The v1 diagnostic projection matches raw
  local TRX hashes, lengths and result multiplicities. ParentSHA/490/1 coordinates
  are synthetic local diagnostics, not GitHub provenance or acceptance authority.

At **2026-09-07T19:02:16Z / September8 03:02:16 Shanghai**, existing489 run
**34152951173**, attempt1, remained in_progress with mandatory SQL tests running.
Its CodeQL job101838810418 failed; authenticated annotations again state code
scanning is not enabled. No repository settings, permissions or paid features
were changed, and no run was dispatched/rerun/cancelled. Hosted486 remains the
terminal disk-exhaustion observation with no complete SQL diagnostic artifact;
its failed signed-log downloads were not retried. Inherited483 failures,
484/485aborts, fullPython **4324 / 84 failures / 243 errors / 46 skips**,24WindowsTLS
failures and protected catalog14failures remain unresolved/not revalidated here.

Source history remains on GitHub with one active checkout and classified generated
output. No user files, old archives, CRM integration or denied scopes were changed.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round489

Round489 is a **test-only archive admission correction**, not a production path
validation change. Hosted484 and485 reported an assertion failure in the combined
nested-evidence/unexpected-entry/reparse test. Its link was an extra root entry,
so exact-root admission rejected it before the expected reparse check. This is
not evidence of a security bypass. The portable structural checks now have a
separate, accurately named test. Seven new declared link cases cover the archive
root, manifest, segments directory, segment, detached evidence, unexpected root
entry and unexpected segment entry. Required-entry links must retain the reparse
diagnostic; extra-entry links must retain the existing root/segment-set diagnostic.
The tests verify the original authenticated archive before and after rejection,
compare source manifest/segment/evidence hashes, and unlink aliases without
recursively traversing their targets before fixture cleanup.

The original named test reported one local pass but could silently return on
link-creation failure. A separate local capability probe confirmed Windows
`ERROR_PRIVILEGE_NOT_HELD` (1314, HRESULT0x80070522). The new discovery probe reports
an explicit skip ONLY for that Windows IOException. Permission-denied, disk-full,
sharing, missing-file, unsupported-platform and non-Windows errors are not converted
to skips; nine classification regressions passed. No privilege, global setting,
native-loader or platform workaround was applied. This is not a fabricated local
expected-red result: the inherited hosted failure is the observed failing test.

Validation on the existing Windows host:

- Focused archive/capability selection: **55 = 54 passed / 1 skipped**. All seven
  declared real-link cases are represented by **one local theory skip**, not seven
  executed cases. Their actual rejection and source-preservation assertions still
  require a capable hosted run; zero local symlink rows executed.
- Full Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Selected Integration:
  prior146 plus55 archive cases, **201 = 192 passed / 9 skipped**. The exact inherited
  `(testName, outcome, error message)` multisets, including multiplicity, match486.
  The full-suite exit1 remains a failure, not an accepted baseline exemption.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, format
  and **17 Gates** passed. Direct/transitive NuGet vulnerability audit covered all
  **23 solution projects with zero vulnerable rows**; all23lockfiles are unchanged.
  All1260reviewed build inputs matched. Final source admission also checks Replay,
  runtime-state exclusion and repository text hygiene after this status edit.
- All production source, tools, workflows, schema, fixtures, Replay identities and
  the three protected catalog/formatter/test hashes are byte-unchanged. The only
  reviewed source changes are this status and two archive test files. Diagnostic
  exporter remains v1; the local projection uses synthetic parentSHA/489/1 coordinates
  and is not hosted provenance, checkpoint authority or production acceptance.

Hosted486 run **34149347110**, attempt1, is now terminal failure. Job101828120245
completed at **2026-09-07T18:36:17Z**. The mandatory SQL test step and diagnostic
projection both failed; minimized diagnostic upload was skipped and the terminal
artifact inventory contains no mandatory-test diagnostic report. Its authenticated
runner annotation records `System.IO.IOException: No space left on device` while
writing the runner diagnostic log. This establishes an observed disk-exhaustion
failure, not the outcomes of the missing SQL cases or the cause of earlier CTS
aborts. No complete job log was acquired: two bounded HTTPS attempts failed, with
the classified retry returning404 from the signed blob URL. No certificate or
transport policy was changed, and no further log retry was made in this turn.
The completed CodeQL job101828120385 also failed; authenticated check annotations
explicitly report that code scanning is not enabled for this repository. No
repository settings, permissions, paid features or workflow protections were changed.
Hosted484 and485 Integration runs aborted with an unhandled disposed
CancellationTokenSource.Cancel/threadpool stack. Partial counts, missing tests and
low-disk warnings do not establish their specific crash cause or complete SQL
validation. No487implementation exists;488has only an ordinary plan. Neither is a
tested change.

Inherited full Python **4324 / 84 failures / 243 errors / 46 skips**,24WindowsTLS
failures, protected catalog14failures, hosted483 added inherited failures and
incomplete/aborted hosted SQL validation remain unresolved. No new source version
is production accepted. Version storage remains one active checkout plus Git
metadata and GitHub source history, with classified generated output only.

**Overall: repository/local contract NOT passed; live production acceptance pending.**

## Previous local verification: round486

Round486 corrects a trigger-declaration compatibility rejection without relaxing
reviewed body or execution-state checks. Pinned terminal483 run **34144747050**,
attempt1, reports four distinct trigger mismatches: reviewed CREATE OR ALTER,
stored CREATE, two fewer tokens and first difference2. Each tuple appears145times
in its console; these are diagnostic occurrences, not unique test counts. Tests
now prove that changing ONLY the declaration reproduces all **4 complete stored
normalized-definition SHA256 values**, not merely matching a suffix length.

The existing ordinal equality was first extracted into a private predicate with
byte-verified identical behavior. After meaningful expected-red tests, that
predicate gained only two anchored header variants: CREATE TRIGGER and ALTER
TRIGGER against a reviewed CREATE OR ALTER TRIGGER. Every remaining token must
match exactly. The shared SQL normalizer, all procedure/fragment checks, trigger
metadata/event/execution-state checks, raw diagnostic metadata and schema are
byte-unchanged. Neither literals, grouping, operators nor body tokens are removed.
The diagnostic AST contract now binds to the extracted predicate; its configured
expectation independently enumerates the three concrete reviewed SQL spellings,
while body drift must retain its exact original raw-hash mismatch diagnostic.

Validation on the existing Windows host:

- New expected-red: **25 = 16 passed / 8 assertion failures / 1 SQL theory skip**.
  The extracted baseline predicate is exactly the original ordinal comparison.
  Final unchanged new tests: **24 passed / 1 skipped**. The four full-hash proofs,
  malformed/embedded declarations and exhaustive replacement/deletion/insertion
  of each suffix token cover all four reviewed definitions and declaration forms.
- Combined new and existing diagnostic cases: **51 = 49 passed / 2 skipped**.
  The new configured theory has **6 real-SQL rows** (three declarations, unchanged
  or drifted body). It validates actual stored definitions in fixture-owned
  databases and expects only body drift to reject. These rows are **1 local skip**,
  not SQL execution or acceptance; original diagnostic SQL rows also remain skipped.
- Full Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Same **121** Integration
  baseline plus25new: **146 = 138 passed / 8 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets, including multiplicity, match485.
  Full-suite exit1 is retained; no existing failure is waived.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, format
  and **17 applicable Gates** passed. All **1259** build inputs matched before this
  status-only update. Both test files are unchanged since expected-red execution.
  Local diagnostic raw TRX hashes/lengths/outcome multiplicities match; parent SHA
  plus **486/1** are synthetic local coordinates, not hosted provenance.
- NuGet audit: **23 projects / zero direct or transitive vulnerable rows**;
  **23 lockfiles**, Replay and protected catalog/formatter sources are unchanged.

Terminal483 diagnostics confirm all **27** new cases passed (25portable/2realSQL),
but four inherited outcomes changed passed-to-failed versus482: two SSE finalization
and two broad-database-metadata visibility cases. These failures remain unresolved.
The log and diagnostic artifact were acquired once with digest verification and
in-memory ZIP handling; they are diagnostic-only, not acceptance authority.

Pinned485 run **34147750655**, attempt1, is also terminal failure. At **2026-09-07
17:42:37 UTC / September8 01:42:37 Shanghai**, the Integration test host aborted
with an unhandled `ObjectDisposedException` from `CancellationTokenSource.Cancel`
on a thread-pool worker. Its reported partial Integration counts are **3740 =
3732 passed / 1 failed / 7 skipped**; Unit **5702 = 5683 passed / 15 failed / 4 skipped**.
The Integration failure is an Event archive unexpected-entry/reparse-point case.
**1297** case occurrences present in483 are absent; no new fixture-isolation or
trigger-diagnostic rows were reported. Missing cases are not passed or skipped,
and reduced failure counts are not improvement. The sparse crash stack does not
establish a causal link to fixture isolation. Its SQL isolation/resource impact
therefore remains unvalidated.485 log/artifact were acquired once/digest-verified.
484 was still in progress at **17:43 UTC**; no CI run was rerun/restarted/cancelled.

Inherited full-Python failures,24WindowsTLS failures, catalog failures and the
CodeQL feature/settings blocker remain unresolved. Denied410/431/458/480 and
CRM/main API/Node, release/signing/deployment and permissions/settings are
untouched. One checkout; generated output remains classified with cache/build
reuse. No source-version copies/ZIPs/binary backups or user-file moves/deletes.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round485

Round485 corrects the shared SQL integration fixture, not production schema or
validation policy. Pinned hosted481 and482 each contain **54** append-only recovery
evidence failures in `SqlServerAgentJobStoreDatabase.ResetAsync`. The previous
reset disabled every agent-table constraint before bulk deletion; the immutable
recovery trigger rejected deletion, preventing the final constraint re-trust phase.
Reset now creates a fresh fixture-owned database using the existing full schema,
configures admission mode0 at expected version1, and publishes the connection string
only after both operations succeed. It never erases old evidence or disables a
trigger/constraint. The existing owned-database creation, tracking and collection
teardown are byte-unchanged. This uses one extra disposable database per reset,
retained until collection teardown; hosted resource/runtime impact remains pending.
All **47** source call sites reset at test start before capturing a connection string
or constructing stores. No existing test method or production source/schema changed.

Validation on the existing Windows host:

- New expected-red results on the unchanged fixture: **4 = 1 passed / 2 assertion
  failures / 1 SQL-only theory skip**. After correction, the same unchanged tests
  report **3 passed / 1 skipped**. Portable contracts bind to the actual reset
  method and its publication order/no-mutation path; an executable test verifies
  an uninitialized fixture stays unavailable without opening a connection.
- The real-SQL theory has **2 configured rows**, with and without a canary row.
  It checks generation isolation, retained old canary state, initialized admission,
  trusted/enabled constraints, unchanged trigger hashes, and actual append-only
  rejection even for a zero-row delete. These rows are **1 local skip**, not SQL
  execution or acceptance. The existing locally-unconfigured SQL boundary is intact.
- Full Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Same **117** Integration
  baseline plus new tests: **121 = 114 passed / 7 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets, including duplicate multiplicity,
  match round484. Full-suite exit **1** is retained; no failure was waived.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, format
  verification and **17 applicable Gates** passed. Two earlier compile failures
  are retained: a missing Roslyn namespace import and an analyzer-required
  equivalent assertion form, both corrected before expected-red execution.
  No compiler warning, analyzer, test or Gate was disabled/suppressed.
- NuGet audit: **23 projects / zero direct or transitive vulnerable rows**;
  **23 lockfiles**, Replay and protected catalog/formatter sources are unchanged.
  All **1258** final build inputs matched before this status-only update. Local
  diagnostic raw TRX hashes, lengths and outcome multiplicities were verified;
  parent SHA plus **485/1** are synthetic local coordinates, not hosted provenance.

Pinned round482 run **34142865546**, attempt1, is terminal failure. Its log and
payload-minimized diagnostics were downloaded once with digest verification and
in-memory ZIP handling. Hosted Unit: **5701 = 5682 passed / 15 failed / 4 skipped**;
Integration: **5010 = 4596 passed / 407 failed / 7 skipped**. All **5** new admission
cases passed (**2 portable / 3 real SQL**), and the existing legacy-column rejection
case changed from failed to passed. However, one existing hostile-observer SSE case
changed from passed to failed: expected active-stream gauge0, observed1. Thus hosted
inherited outcomes are NOT identical to481; the new failure remains unresolved.
Round483 and484 were still in progress at **2026-09-07 17:19 UTC / September8 01:19
Shanghai**. No run was dispatched, restarted, rerun or cancelled. This fixture
revision requires its own hosted SQL validation; earlier runs cannot validate it.

Inherited full-Python failures, **24 Windows TLS failures**, catalog failures and
the CodeQL feature/settings blocker remain unresolved. Denied410/431/458/480,
CRM/main API/Node, release/signing/deployment and permissions/settings remain
untouched. One checkout; generated outputs stay classified with cache/build reuse.
No source-version copies, source ZIPs, binary backups or user-file moves/deletes.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round484

Round484 addresses the permission-query collation conflict observed in pinned hosted
runs479 and481. A minimal ledger-auditor identity was rejected while reading
`PermissionSql`: SQL reported conflicting `SQL_Latin1_General_CP1_CI_AS` and
`Latin1_General_CI_AI` collations in `UNION ALL`/`DISTINCT`/`ORDER BY`. The outer
permission-identity projection now explicitly uses `Latin1_General_100_BIN2` before
DISTINCT and ordering by its alias. Binary identity comparison avoids case/accent
folding before the existing ordinal client-side set; DATABASE_DEFAULT is not used.
Reversing this one projection and removing its two-line comment reproduces the
original source byte-for-byte. All eight permission branches, predicates, metadata
visibility and server-edition checks, source-context and permission-snapshot
comparison, exception handling and fail-closed decisions remain unchanged.

Validation on the existing Windows host:

- One new portable production-query contract failed on the unchanged source, then
  passed without changing the test. Focused ledger coverage: **61 = 51 passed /
  10 SQL-only skips**. Existing tests are byte-unchanged after removing new methods.
- Configured SQL coverage adds **4 executable cases**: three database collations
  exercising actual minimal-auditor reads then mutation identities from all eight
  permission branches, plus a mixed-implicit-collation projection test derived from
  the production query. The latter requires the old projection to fail and the new
  projection to retain case/accent/Unicode distinctions while deduplicating exact
  identities. The three-row theory and one fact are **2 local skips**, not passes.
  No local SQL endpoint is configured; this correction still needs hosted execution.
- Full Unit: **5700 = 5681 passed / 14 failed / 5 skipped**. Same **115** Integration
  baseline plus new SQL tests: **117 = 111 passed / 6 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets, including duplicate multiplicity,
  match round483. Full-suite exit **1** remains visible; no failure was waived.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, whole-
  solution format verification and **17 applicable Gates** passed. NuGet audit:
  **23 projects / zero direct or transitive vulnerable rows**. **23 lockfiles**,
  Replay and protected catalog/formatter sources are unchanged. All **1257** build
  inputs matched before this status-only update. Diagnostic raw TRX hashes, lengths
  and outcome multiplicities were verified; parent SHA plus **484/1** are synthetic
  local coordinates, not GitHub provenance or acceptance authority.

Pinned round481 run **34141124874**, attempt1, is terminal failure. Its authenticated
read-only diagnostics were downloaded once with digest verification; ZIP processed
in memory only. Hosted Unit: **5701 = 5682 passed / 15 failed / 4 skipped**; hosted
Integration: **5005 = 4591 passed / 407 failed / 7 skipped**. Its six named upgrade-
check regression cases passed (four portable and two real-SQL rows); the ledger
minimal-auditor collation failure remains in that pre484 revision. Aggregate count
changes are not proof of fixing other failures. Round482 **34142865546** and
round483 **34144747050** were still live at **2026-09-07 16:57 UTC /
2026-09-08 00:57 Shanghai**; neither was restarted, rerun or cancelled.

Inherited full-Python failures, **24 Windows TLS failures**, other hosted SQL
failures and CodeQL feature/settings blocker remain unresolved. Denied410/431/458/
480 and CRM/main API/Node, transport configuration, signing, release/deployment,
permissions/settings and checkpoint authority remain untouched. One checkout and
classified output/build/cache reuse; no source copies or user-file moves/deletes.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round483

Round483 adds bounded troubleshooting metadata to the existing strict canonical
trigger-definition rejection. Retained hosted479 diagnostics contain 145 action-
journal incompatibility blocks naming four trigger mismatches, but do not expose
the stored definition or distinguish declaration differences from body drift.
No root cause is assumed: CREATE/ALTER declarations are **not** canonicalized away.
The existing ordinal comparison, tokenizer, fragments, events, execution-state,
CALLER and dynamic-SQL checks are unchanged. Reversing only the message call and
removing its two new helpers/import reproduces the original validator byte-for-byte.

The diagnostic includes SHA256 fingerprints of the complete normalized definitions,
allowlisted declaration labels, normalized-token counts and a one-based first
mismatch position. It does not echo SQL tokens, body text, literals, comments or
identifiers from database metadata. Token comparison uses spans rather than an
additional token array. Fingerprints/positions are diagnostic information, never
schema-admission, checkpoint or production-acceptance authority.

Validation on the existing Windows host:

- The unchanged-message extraction built cleanly. New expected-red results:
  **26 = 1 passed / 24 diagnostic assertion failures / 1 SQL-only theory skip**.
  After implementation, **25 portable cases pass** with the same unchanged tests.
  Cases cover exact hashes/index/counts, declaration allowlisting, body/header drift,
  empty/prefix inputs, comments/case, one-million-character private content,
  single-line bounded output, and binding to the unchanged actual rejection branch.
- The configured real-SQL theory reads actual `sys.sql_modules` metadata and calls
  the production trigger validator before/after body drift. Its **2 parameter rows**
  are **1 local skip**, not SQL execution. Entire focused validator selection:
  **126 = 74 passed / 52 SQL-only skips**. No local SQL endpoint is configured.
- Full Unit: **5699 = 5680 passed / 14 failed / 5 skipped**. Same **89** Integration
  baseline plus new26: **115 = 111 passed / 4 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets, including duplicate multiplicity,
  match round482. Both full-suite runs retained exit **1**; no failures were waived.
- Strict `--locked-mode --force` restore, zero-warning/error Release build, whole-
  solution format verification and **17 applicable Gates** passed on final source.
  Initial hand review and the text-hygiene Gate found raw control characters in
  three new classifier literals. They were changed to equivalent C# Unicode escapes;
  the failed Gate record remains, and build, focused/full tests, format, audit and
  all17Gates were rerun. No existing test, normalizer or Gate was weakened.
- NuGet direct/transitive audit: **23 projects / zero vulnerable rows**;
  **23 lockfiles**, Replay and protected catalog/formatter sources unchanged.
  All **1257** final build inputs matched before this status-only update. Local
  diagnostic raw TRX hashes, lengths and outcome multiplicities were verified.
  Parent SHA plus **483/1** are synthetic local coordinates, not hosted provenance.

Round481 run **34141124874** and round482 run **34142865546** were still in progress
at the read-only **2026-09-07 16:42 UTC / 2026-09-08 00:42 Shanghai** observations.
Neither was restarted. This new source revision needs its own hosted validation;
stored-definition evidence and real SQL acceptance remain pending.

Inherited full-Python failures, **24 Windows TLS failures** and the repository's
CodeQL feature/settings blocker remain unresolved. Denied410/431/458/480 and
CRM/main API/Node, signing, release/deployment, permissions/settings and checkpoint
authority remain untouched. One checkout and classified output/build/cache reuse;
no local source-version copies or user-file moves/deletes.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round482

Round482 preserves the actionable, fail-closed job-store startup error for known
incompatible columns. Previously, required-column metadata errors were collected,
but database-definition validation still ran a retry-lineage data query against
those missing or incompatible columns before reporting the schema error. Definition
validation now runs only after every required column matches. The existing final
rejection still includes column and missing-object errors. Healthy column metadata
still dispatches every unchanged index, constraint, procedure and topology check.
No SQL exception is caught/ignored. Reversing the single guarded initializer change
reproduces the original production file byte-for-byte. DDL and existing tests are
unchanged; this is not a repair of unrelated trigger, permission or recovery issues.

Validation on the existing Windows host:

- Two new portable syntax contracts exercise the actual validation method:
  before the fix, **1 passed / 1 expected failure**; after it, **2 passed**.
  The real-SQL startup theory covers absent schema, legacy columns and incompatible
  parent-column type, with repeated real initialization calls. Its **3 configured
  parameter rows** are **1 local theory skip**, not three executions or passes.
- Focused startup coverage: **30 = 2 passed / 28 SQL-only skips**. Existing legacy,
  malformed-schema and import cases remain intact. No local SQL endpoint is
  configured; hosted mandatory SQL results are still required.
- Full Unit: **5699 = 5680 passed / 14 failed / 5 skipped**. The same **86** scoped
  Integration baseline plus new cases: **89 = 86 passed / 3 skipped**. Exact
  inherited `(testName, outcome, error message)` multisets match round481, including
  duplicate-name multiplicity. Full-suite exit **1** remains visible; no waiver.
- Strict `--locked-mode --force` restore, Release build with no warnings/errors,
  whole-solution format verification and **17 applicable Gates** passed. All
  **1256** build inputs matched the tested source before this status-only update.
  The initial new-test namespace compiler error was corrected only in the new test;
  its failed build and the expected-red test outputs remain recorded.
- NuGet direct/transitive audit covered **23 projects / zero vulnerable rows**.
  **23 lockfiles**, Replay and protected catalog/formatter sources remain unchanged.
  Catalog tests retain **26 cases / 14 failures**. Local diagnostic raw TRX hashes,
  lengths and outcome multiplicities were verified; parent SHA plus **482/1** are
  explicitly synthetic local coordinates, not hosted or checkpoint provenance.

Pinned terminal round479 run **34137682143** failed: Unit **5701/15 failed**,
Integration **4999/417 failed**. Its **13** added normalization cases passed,
including the real-SQL default-metadata case; the legacy startup rejection case
still failed. There are **30** additional Integration results versus round478,
not fully explained by those 13 cases; no same-coverage improvement is claimed.
Artifact digest, identities and console totals were verified without retaining or
extracting a ZIP. Hosted raw TRX hashes remain producer declarations. A redundant
exclusive inventory write failed after the log/summary/inventory were saved; those
records were preserved and the log was not redownloaded. Round481 run **34141124874**
remained in progress at **2026-09-07 16:15 UTC (2026-09-08 00:15 Shanghai)** and was
not restarted. This new source branch requires its own hosted observation.

Inherited full-Python failures and **24 Windows TLS failures** remain unresolved
and were not rerun or bypassed. Denied410/431/458/480, CRM/main API/Node, signing,
release/deployment, permissions/settings and checkpoint authority are untouched.
One checkout and the existing classified output archive are reused; no user files
were moved/deleted and no local source-version copies were created.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round481

Round481 defers four reviewed CHECK-constraint installations until the preceding
legacy ADD COLUMN batches have executed. The job owner and conversation owner,
idempotency-pair and hash-format checks previously bound new columns in the outer
migration batch before those dynamic additions. Only the four literal ADD plus
`WITH CHECK CHECK` statement pairs now execute through constant `sys.sp_executesql`.
Decoding those four literals and removing their wrappers reproduces the original
SQL file byte-for-byte: predicates, enabling/trust checks, guards, order, collation,
owner backfill, fail-closed throws and transaction/GO boundaries are unchanged.
No dynamic identifiers/user data, validator relaxation or test-fixture bypass was
introduced. Existing populated-legacy and rejection tests remain unchanged.

Validation on the existing Windows host:

- Four new portable regressions failed before the SQL change and passed afterward.
  The full-schema fresh/original-legacy/reapplication SQL theory has two configured
  parameter rows, but is reported locally as **one skipped theory**, not two passes.
  No local SQL test endpoint is configured; actual SQL execution remains pending.
- Focused migration selection: **14 = 4 passed / 10 SQL-only skips**. Both existing
  table-schema source-contract cases also passed. Skipped cases are not acceptance.
- Full Unit: **5699 = 5680 passed / 14 failed / 5 skipped**. Same 81 Integration
  baseline plus new cases: **86 = 84 passed / 2 skipped**. Exact inherited
  `(testName, outcome, error message)` multisets match round479. Raw solution exit
  **1** and all 14 protected catalog failures remain, with no tolerance/retry.
- Strict locked-mode restore, zero-warning/error Release build, whole-solution
  format verification and **17 applicable Gates** passed. All **1255** reviewed
  build inputs matched before this status-document-only update. An initial new-test
  analyzer error was corrected using the required `Assert.Single` predicate overload;
  the analyzer itself was not disabled or changed.
- NuGet.org direct/transitive audit: **23 projects / zero vulnerable rows**;
  **23 lockfiles**, Replay and the protected catalog source are unchanged.
  Raw TRX hashes/lengths and diagnostic outcome multiplicities were checked.
  Parent SHA plus **481/1** are explicitly synthetic local diagnostic coordinates,
  not hosted provenance, checkpoint authority or production acceptance.

Actual round478 run **34136128672** is terminal failure. Its pinned job log and
minimized diagnostic artifact were fetched once; artifact digest, source/run/attempt,
shape and console totals were verified without archive extraction or retaining a ZIP.
Hosted Unit: **5701 = 5682 passed / 15 failed / 4 skipped**; Integration:
**4969 = 4543 passed / 419 failed / 7 skipped**. Integration cardinality differs from
round477 by **442**; this is not a same-coverage improvement claim. Four selected
legacy migration methods still failed with missing owner/idempotency column errors.
The separate protected Linux custody step was skipped and its upload failed.
Hosted raw TRX hashes remain producer declarations, not independently downloaded raw
TRX evidence. Round479 run **34137682143** was still in progress at the read-only
observation on **2026-09-07 at 15:58 UTC**; it was not restarted.

Round480's rejected formatter/test edit was not retried or replaced. Formatter/tests,
denied410/431/458 boundaries, CRM/main API/Node, checkpoint authority and all
publication/deployment/settings controls remain untouched. Inherited full-Python
failures and **24 Windows TLS failures** remain unresolved and were not rerun here.
No source-version backups, user-file moves/deletes or additional checkout were made.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round479

Round479 corrects one SQL startup schema-contract mismatch: actual default
expressions were passed through `NormalizePredicate`, but the reviewed revocation
clock default was stored as raw `sysutcdatetime()`. The canonical actual value
therefore could not equal the raw expected value. The expected reviewed
`SYSUTCDATETIME()` now uses the same existing normalizer. This does not change the
normalizer, SQL DDL, default names/columns, metadata queries, strict comparisons or
failure behavior. One existing test's raw-string expectation was corrected to the
canonical contract; existing missing/wrong-default rejection cases remain intact.

Validation on the existing Windows host:

- Expected-red regression: **13 = 6 passed / 6 failed / 1 SQL-only skip**, explicitly
  reproducing `sysutcdatetime()` versus `sysutcdatetime`. Raw failures are retained.
- After the correction, **12 new portable cases passed**. A new actual-SQL metadata
  case invokes the production `ValidateDefaultsAsync` and requires no default
  errors from the reviewed schema; it is **1 local skip**, not SQL acceptance.
  There is no configured local SQL test endpoint and no skip-policy change.
- Whole action-journal schema test class: **100 = 49 passed / 51 SQL-only skips**.
  This includes 37 existing portable cases and 12 new portable cases; the 51
  unexecuted cases must not be treated as passes.
- Full Unit: **5699 = 5680 passed / 14 failed / 5 skipped**. The same **68** SQL-free
  Integration baseline plus new regressions: **81 = 80 passed / 1 skipped**.
  Inherited `(testName, outcome, error message)` multisets exactly match round478,
  preserving duplicate display-name multiplicity. Raw solution exit **1** remains.
- Strict locked-mode restore, zero-warning/error Release build and whole-solution
  format verification passed. All **1254** recorded build inputs matched the
  tested source before this status-document-only update.
- NuGet.org direct/transitive audit inspected exactly **23 solution projects** with
  **zero vulnerable rows**; **23 lockfiles**, Replay and the protected catalog
  source remain unchanged. The catalog remains **26 cases / 14 failures**.
  **17 applicable Gates passed** without edits to their enforcement rules.
- The diagnostic projection matched actual TRX hashes, lengths and outcome
  multiplicities. Parent SHA plus **479/1** are explicitly **synthetic local
  canary coordinates**, not GitHub provenance or checkpoint authority.

Hosted476 contained **144 mixed action-journal schema error blocks** that included
this default mismatch and four independent trigger mismatches. This change is not
a claim that those 144 tests, the triggers, agent-job/conversation checks, SQL
privileges or append-only recovery failures are fixed. Latest read-only observations
still show runs **34133870308** (round477) and **34136128672** (round478) in progress.
The inherited full-Python failures and **24 Windows TLS failures** remain unresolved;
they were not rerun or bypassed. CRM/main API/Node, denied410/431/458 boundaries,
checkpoint authority and publication/deployment settings remain untouched.
No user files or old archives were moved/deleted, and no local source-version
backup was created. Actual mandatory SQL and other live acceptance remain pending.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round478

Round478 makes Unix safe-read lock ownership explicit. SHA256, byte/text reads
and bounded file copying release the same admitted handle's shared flock before
stream disposal/handle close, including early validation/limit exits, cancellation
and destination errors. Nested cleanup still disposes the stream and handle if
unlock fails; unlock errors remain sanitized failures. Admission lasts through
postread containment validation. Native no-follow/close-on-exec flags, nonblocking
fail-closed admission and Windows sharing are byte-identical to round477.
No source reopen, sharing relaxation, retry/sleep/GC tolerance or runtime-private
state manipulation was introduced. See `docs/SAFE_FILE_LOCK_RELEASE.md`.

Validation on the existing Windows host:

- Strict `--locked-mode --force` restore, zero-warning/error Release build and
  whole-solution `dotnet format --verify-no-changes` passed. The reviewed build's
  904 compilation/configuration/lock inputs still match the tested source.
- New portable cases: **10 passed**. The new Linux-only descriptor-alias theory is
  **1 explicitly skipped local theory** with **3 Linux data rows awaiting hosted
  execution**; these are not local passes. It pauses an actual copy and requires
  exclusive reopen after success/cancellation/destination failure while an alias
  remains open. It does not fork, install native code or change global settings.
- Focused safe-file/discovery/index/reference suite: **129 total = 128 passed,
  1 skipped**. Full Unit: **5699 = 5680 passed, 14 failed, 5 skipped**. The same
  constrained SQL-free Integration selection: **68 passed**. The solution's raw
  exit **1** is retained. This local selection is not mandatory SQL acceptance.
- Excluding the new class, every inherited `(testName, outcome, error message)`
  multiset matches round477, including duplicate display-name multiplicity.
  Protected catalog remains **26 cases / 14 failures**, with its source unchanged.
- Actual two-TRX diagnostic export passed; raw lengths/hashes and result
  multiplicities match. Parent SHA plus run **478/1** are explicitly **synthetic
  local canary coordinates**, not GitHub provenance or production acceptance.
- NuGet.org direct/transitive vulnerability audit inspected exactly **23 solution
  projects**, reporting **zero vulnerable rows**. All **23 lockfiles** and the
  Replay tuple remain unchanged. Replay, NuGet, text/runtime/submission/admission,
  GitHub artifact/attestation/dependency/CodeQL/Dependabot/merge-queue and workflow
  shell/release Gates passed without changes to their rules.
- Existing diagnostic/upload **76 tests (2 skips)**, selected workflow **188
  (4 skips)** and recovery/publication **92 (1 skip)** suites passed. These
  selections overlap; do not sum them as unique coverage.
- Retained red evidence: initial **4 missing-lifecycle source-contract failures**;
  first postimplementation **2 source checks** matched a comment's English word
  `while`. Rewording only that comment resolved them; neither test nor runtime
  requirement was weakened. The inherited full-Python failures and **24 Windows
  TLS Integration failures** remain unresolved and were not retried.

Actual hosted evidence remains separate:

- Round477 commit `4961a10b7a186897da0efca3589ffe56fd60db7d` is uploaded. Its private
  remote tree's **1252 blobs/modes** match the committed source. Run **34133870308**
  attempt **1** remains in progress at the latest observation; no rerun/dispatch,
  release, signing, merge or settings change occurred.
- Round476 run **34129498275**, attempt **1**, is terminal **failure**: Unit
  **5688 = 5669 passed / 15 failed / 4 skipped**; mandatory SQL Integration
  **4986 = 4563 passed / 416 failed / 7 skipped**. Its final log was retained
  once. CodeQL also failed because code scanning is not enabled; no feature or
  permission change was authorized or made.
- Round475's two post-completion safe-file exclusive-open failures remain
  causally unproven. Their absence from round476 minimal console output does
  not establish named-case acceptance. The new descriptor-alias fixture models
  an ownership lifetime risk; it does not prove how those hosted failures arose.
  The close-on-exec flag was already present. Linux/macOS runtime acceptance of
  the new cleanup requires actual platform evidence.

No CRM/main API integration, Node execution, TLS workaround, denied410/431/458
reroute, checkpoint authority/signing/index change, user-file deletion/move or
local source-version backup is part of this change. Source version storage stays
on explicit reviewed nondefault GitHub branches, with one working checkout.

Overall: **repository/local contract NOT passed; live production acceptance pending**.

## Prior local verification: round477

This revision adds payload-minimized diagnostics to the existing mandatory SQL
solution test step. The actual round473 hosted artifact contained 162 members and
zero TRX files; console totals could not prove named new-case outcomes. The solution
step now records default-named TRX files and exports one bounded JSON projection
from exactly the two expected test assemblies. Only that JSON is uploaded, including
after a failed test step; raw TRX, display names/theory arguments, errors/output,
paths, machine names, timestamps and attachments are not uploaded by this new flow.
See `docs/MANDATORY_TEST_DIAGNOSTICS.md` for the exact scope and limitations.

- The exporter preserves every test execution, repeated test-ID multiplicity,
  failures and skips. Missing/malformed/inconsistent or oversized inputs fail
  diagnostics export. Output is created exclusively. Source/run/attempt coordinates
  identify supplied metadata, not authenticity; export success is explicitly not
  test success, acceptance, a checkpoint checker or a release authority.
- Mandatory SQL environment, unfiltered solution invocation, console logger,
  no-build/no-restore, test failure and existing artifact contracts are retained.
  No retry, continue-on-error, CI skip, release/signing or permission changes.
  Exactly one pinned single-file upload was added. Existing exact upload counts
  changed from 28 to 29 overall and 8 to 9 in this workflow; invariant checks remain.
- New diagnostics tests: 36 = 35 passed / one Windows symlink skip. Combined new
  diagnostics and existing upload tests: 76 = 74 passed / two skips. Existing
  selected workflow suite: 188 = 184 passed / four skips. Recovery/publication:
  92 = 91 passed / one skip. These suites overlap; do not sum them as unique tests.
- Final actual local solution recording: Unit 5,688 = 5,670 passed / 14 failed /
  four NotExecuted; the unchanged SQL-free Integration selection has 68 passes.
  Every (testName, outcome, error message) multiset matches round476 exactly,
  including duplicate display-name multiplicity. Protected catalog remains
  26 cases / 14 failures with unchanged source SHA. Raw solution exit 1 is retained.
  Both actual TRXs were projected with matching raw hashes and result multiplicity.
  Parent SHA / run 477 / attempt 1 in that local report are synthetic canary
  coordinates, NOT a GitHub run or actual mandatory SQL acceptance.
- Strict `--locked-mode --force` restore, zero-warning/error Release build,
  final whole-solution format and NuGet direct/transitive audit passed (23 projects,
  no vulnerable rows). All 23 lockfiles, production/SQL sources and Replay tuple
  are unchanged. The 901 current .NET compilation/lock inputs match the final build.
- Applicable NuGet/Replay/text/runtime/submission/production and release shell,
  GitHub artifact/attestation/dependency-review/CodeQL/Dependabot/merge-queue and
  admission-construction Gates passed. Windows manifests: 56 valid, zero invalid,
  errors or skips; all seven artifact lengths/hashes match. Actionlint and strict
  unchanged-pin zizmor both passed all seven workflows. Execution inputs stayed stable.

Verification-driven corrections are retained, not hidden: the missing-logger baseline
failed as expected; the first solution recording had two extra exact-upload-count
failures (16 total versus the inherited 14), and the standalone count baseline also
failed before the exact counts were updated. Initial zizmor reported three findings
for direct GitHub expression expansion in the new shell arguments; these now use
quoted built-in GITHUB_* environment variables, with regression coverage and no
scanner suppression. One initial release Gate invocation used a directory instead
of its required workflow filename; the corrected invocation passed without a bypass.

Actual round474 hosted validation is terminal failure: Unit 5,434 = 5,413 passed /
17 failed / four skipped; Integration 4,986 = 4,562 passed / 417 failed / seven skipped.
Its retained log contains zero QUOTENAME syntax failures, but no named new-case
acceptance evidence. At the retained 2026-09-07 observations, round475 run 34127353467
and round476 run 34129498275 still had mandatory SQL validation running. Their CodeQL
jobs failed because code scanning is not enabled; no repository feature, permission
or required check was changed. Hosted diagnostics for this new revision are pending.

The 24 inherited Windows TLS failures and full Python discovery result (4,324 cases,
84 failures, 243 errors, 46 skips) remain unresolved and were not retried. No forbidden
native/TLS/catalog/checkpoint workaround, sealing or central-index edit. Node/main API
remains unconnected; only CRM is paused. One checkout and reused classified output;
no local source-version copies, user-file cleanup, merge, force push, CI skip,
release/tag/dispatch, signing, binary publication or deployment.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round476

This revision repairs portable Developer tool-path admission, following the actual
round472/473 Linux session failure where absolute-path rejection feedback was missing.
Native rooted-path semantics alone allowed foreign roots to receive different admission
on Unix; this was not proof of an observed outside-workspace read/write. The validator
now rejects leading slash/backslash and ASCII drive prefixes (including drive-relative
`C:file`) before normalization, retains the native check and removes root stripping.
Only `ValidateRelativePath` changes in production. All other validator methods, the
session runner, filesystem authorizers and round474/475 repairs remain byte-unchanged.
See `docs/DEVELOPER_TOOL_PATH_ADMISSION.md` for scope and unchanged boundaries.

- Added 242 cases: 182 validator cases cover all path-bearing action kinds, all three
  edit operations, foreign roots, mixed relative separators, unchanged action payloads,
  traversal/empty fragments, optional project selection and AllowedPaths; 60 real
  session cases prove no invalid-action dispatch and corrected relative recovery,
  with and without durable journaling. The inherited session assertion now checks
  the actual accepted relative edit rather than native IsPathRooted.
- Corrected Windows baseline: 243 = 242 passed / one new source-contract failure.
  The first fixture run retained 49 failures: 48 newly written non-write session
  fixtures lacked the change required by the existing Finish gate, plus the intended
  source-contract failure. Those fixtures now add an explicit permitted change;
  no Finish/runtime contract was weakened. All Windows runtime baseline cases pass;
  the actual retained Linux log, not Windows, supplies runtime-red evidence.
- Focused path/session/glob/filesystem suite: 481 passed. Full Unit: 5,688 = 5,670
  passed / 14 failed / four NotExecuted. All 5,446 inherited (name, outcome, error
  message) tuples, including duplicate display-name multiplicities, match round475.
  Only the 242 new passes were added. Protected catalog stays 26 cases / 14 failures
  with the same source SHA. Raw Unit exit 1 is retained. The same 68 scoped
  Integration cases passed with exactly unchanged tuples; no local real SQL claim.
- Strict `--locked-mode --force` restore, Release build (zero warnings/errors),
  whole-solution format, NuGet direct/transitive audit (23 projects, no vulnerable
  rows), unchanged 23 lockfiles/Replay and applicable NuGet/text/runtime/submission/
  shell Gates passed. Windows manifests: 56 valid, zero invalid/errors/skips;
  all seven artifact hashes/lengths verified. This is not live cluster acceptance.
- Selected Python workflow tests: 188 = 184 passed / four skipped; recovery and
  publication contracts: 92 = 91 passed / one skipped. All recorded execution
  inputs were stable. Only this status document was edited after final test inputs.

The actual prior round473 GitHub run 34123240860 is now terminal failure: Unit
5,422 = 5,397 passed / 21 failed / four skipped; mandatory SQL Integration
4,986 = 4,564 passed / 415 failed / seven skipped. No QUOTENAME syntax occurrences
remain in its log, but the individual new SQL 11 + migration five named results
cannot be established: the minimal console log does not name them and the actual
verified evidence artifact has 162 members, zero TRX. Its GitHub SHA256 matched;
no artifact ZIP, source or binaries were retained locally. Do not infer named-case
acceptance from absence of failures in a minimal log or from aggregate improvements.
There are still real schema, permission and recovery failures to investigate.

Prior round474 run 34125616022 and round475 run 34127353467 are still running their
validation job in observations 07 and 04 respectively. Both CodeQL jobs have failed;
actual annotations include code scanning not enabled. No settings/permissions/paid
features changed and no job was rerun, canceled or dispatched. This revision still
needs its own hosted Linux validation. Existing 24 Windows TLS Integration failures
and the retained full-Python failure set remain unresolved; no TLS-specific retry,
workaround, denied checker reroute, signing, sealing or central-index edits occurred.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round475

This revision repairs a separately observed Linux dependency-graph defect. The
round472 hosted `ProjectIndexerTests` result expected `Sample.csproj` but received
`tests/../Sample.csproj` from a backslash `ProjectReference Include`. The analyzer
now translates both logical Include separators before native full-path/dot-segment
resolution. It does not rewrite the physical repository root, reopen references,
load imports, evaluate MSBuild properties/tasks, or change cached admitted XML,
sensitive-content admission, no-follow reads, bounds or snapshot hashes. See
`docs/PROJECT_REFERENCE_PATHS.md`. All other analyzer methods and the complete
round474 `SafeFileAccess` implementation are byte-unchanged.

- Twelve new cases cover public-index mixed separators, dot segments, nested paths,
  spaces/Unicode, deduplication, cached XML without reopening/evaluation and source
  ordering. Unix fixtures exercise a literal backslash in the physical root.
  Windows baseline: 13 = 12 passed / one new source-contract failure. This is not
  claimed as Unix runtime red; the inherited actual hosted result is the runtime
  evidence. Fixed index/file/discovery suite: 170 passed, including all 12 new cases.
- Full Unit: 5,446 = 5,428 passed / 14 failed / four NotExecuted. All 5,434 inherited
  (name, outcome, error message) tuples exactly match round474; only 12 new passes
  were added. Protected catalog remains 26 cases / 14 failures and its source hash
  is unchanged. Raw Unit exit 1 is retained. The same 68 scoped Integration cases
  passed with identical inherited tuples; no local real SQL acceptance is claimed.
- Strict `--locked-mode --force` restore, Release build (zero warnings/errors),
  whole-solution format, NuGet direct/transitive audit (23 projects, zero vulnerable
  rows), unchanged 23 locks and Replay, NuGet/text/runtime/submission/shell Gates
  passed. Windows manifests: 56 valid, zero invalid/errors/skips; all seven artifact
  lengths/hashes match. This is not cluster admission or deployment acceptance.
- Selected Python workflow tests: 188 = 184 passed / four skipped; recovery and
  publication contracts: 92 = 91 passed / one skipped. Recorded inputs stayed stable.
  One wrongly named submission Gate invocation failed with missing-file exit 2;
  its raw result is retained. The actual existing Gate was inspected and passed,
  without changing its implementation. No full Python rerun or TLS-specific retry.

Actual earlier GitHub validations are still pending in the retained observations:
round474 observation03 / run34125616022, and round473 observation11 /
run34123240860. The latter's CodeQL job already failed because code scanning is not
enabled. Historical observations are pinned to their exact old revisions, independent
of this checkout; no rerun, requirement bypass or repository setting change occurred.
The new repair likewise needs actual Unix/macOS hosted/runtime acceptance. Existing
catalog/TLS/Python failures and all external production acceptance gaps remain open.

repository/local contract NOT passed; live production acceptance pending

## Prior local verification: round474

This revision repairs an actual Linux safe-read admission gap: the retained
round472 hosted log shows all four locked-file test-discovery variants dispatching
shell/durable work instead of rejecting the incomplete discovery. `SafeFileAccess`
used raw no-follow `open` handles without the advisory sharing lock that .NET
acquires for ordinary path-based streams.

Unix file handles now require same-handle shared/nonblocking `flock` admission
before use. Lock errors fail closed, including unsupported filesystem locking;
every failed admission disposes the owned handle and rethrows. The lock remains
owned across bounded reads, hashes and asynchronous copies. No pathname re-open,
retry, lock-disable option, fallback, native-loading helper or private runtime API
was added. Windows behavior, existing no-follow flags, canonical containment,
byte limits and dispatch admission remain intact. This is cooperative exclusion,
not protection against noncooperating writers or a replacement for content-hash
checks. See `docs/SAFE_FILE_SHARE_ADMISSION.md`.

- Twelve new regression cases: exclusive owner denial/recovery and shared-reader
  compatibility for four read modes, three asynchronous-copy lifetime/exit cases,
  and one Unix source contract. Windows baseline: 90 total, 89 passed and the new
  source contract failed. Its refined exception-cleanup contract also failed once
  before implementation. Fixed file/discovery/index/patch suite: 233 passed.
- Full Unit: 5,434 = 5,416 passed / 14 failed / four NotExecuted. All 5,422 inherited
  (name, outcome, error message) tuples match round473 exactly; only the 12 new
  passing cases were added. Protected catalog remains 26 cases / 14 failures with
  unchanged source hash; raw Unit exit 1 is preserved. The same 68 scoped
  Integration cases passed with identical inherited tuples.
- Strict `--locked-mode --force` restore, zero-warning/error Release build,
  whole-solution format, NuGet direct/transitive audit (23 projects, no vulnerable
  rows), all 23 unchanged locks, NuGet/Replay/text/runtime/shell Gates and Windows
  manifest validation passed. Manifest schema validation: 56 valid, zero invalid,
  errors or skips; all seven recorded artifact lengths/hashes match.
- Selected Python workflow contracts: 188 = 184 passed / four skipped;
  recovery/publication contracts: 92 = 91 passed / one skipped. Recorded execution
  inputs remained stable. No full Python rerun or TLS-specific test retry.

These local results do not establish Unix runtime acceptance. The prior SQL
revision's run 34123240860 (head 547d52d) still has mandatory SQL validation running
in the latest retained observation; its CodeQL job failed because code scanning
is not enabled. No prior SQL or new Unix repair is called hosted-accepted from an
in-progress job. No repository feature, permission or workflow requirement was
changed. Historical observers remain pinned to the prior remote revision while
this independent source-only repair proceeds on its own development branch.

The 24 inherited Windows TLS failures and full Python discovery result (4,324
cases, 84 failures, 243 errors, 46 skips) remain unresolved. Replay tuple,
denied-operation boundaries and fail-closed contracts are preserved. No merge,
force push, CI skip, release/tag/dispatch, signing, publication or deployment.
One checkout and reused classified output; no local source-version copies or
user-file cleanup. Node/main API remains unconnected; only CRM is paused.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round473

The previous actual hosted run 34119949001 (head 846963b14cc3326a687feaef95690d2c14521534)
is terminal failure: Unit 5,417 = 5,392 passed / 21 failed / four skipped;
Integration 4,975 = 4,103 passed / 865 failed / seven skipped. The final log has
zero QUOTENAME syntax failures but 859 extracted error blocks for unsupported
`ALTER ANY DATABASE EVENT SESSION`. All five round472 SQL cases failed during
shared initialization before their bodies. This is not SQL migration acceptance.
CodeQL independently reports that code scanning is not enabled; settings and
requirements have not been changed or bypassed.

This revision repairs that production schema permission applicability:

- Reject null and unreviewed EngineEdition values before schema changes and again
  before the permission batch. Existing reviewed engines remain 1/2/3/4/5/8.
- Execute literal database-event DENYs for all three existing restricted roles
  on Azure SQL Database (5) and Managed Instance (8). SQL Server (1/2/3/4) does
  not expose that database-scoped capability; do not change server/login grants.
  No catch, swallowed permission error, startup-validator bypass or fixture bypass.
- Keep all other SQL and role/object/schema/procedure permissions byte-identical.
  Reversing only the reviewed guards/event-DENY changes reconstructs parent SQL
  exactly. `sys.fn_builtin_permissions` is deliberately not a capability probe:
  Microsoft's documentation says it returns a superset across platforms.
- Five new source-contract cases: all five failed against old SQL, all five passed
  after the production-only repair; both previous default-migration contracts pass.
- Eleven real SQL cases are defined: three role fresh/reapply/inherited-GRANT
  denial cases, six null/unreviewed-platform guard cases and two selected-cloud
  branch execution/error-propagation cases. Injected platform values do not prove
  actual Azure acceptance. Local SQL is unconfigured: three new methods and two
  previous methods skipped, zero actual SQL cases executed. No CRM/SQL instance
  was started; normal hosted mandatory SQL validation remains required.

Validation: strict `--locked-mode --force` restore, zero-warning/error Release
build, whole-solution format, direct/transitive NuGet audit (23 projects, no
vulnerable rows), all 23 unchanged locks, NuGet/Replay/text/runtime/shell Gates
and Windows manifest validation passed. Full Unit 5,422 = 5,404 passed / 14 failed /
four NotExecuted; all inherited 5,417 (name, outcome, error message) tuples are
identical to round472, with only five new passes. Protected catalog remains
26 cases / 14 failures / unchanged hash; raw Unit exit 1 is preserved. The same
68 scoped Integration cases passed with identical tuples. Additional affected
permission suites: 88 total, 44 passed / 44 skipped, not 88 passes. Selected Python
workflow contracts: 188 = 184 passed / four skipped; recovery/publication:
92 = 91 passed / one skipped. No recorded execution input drift.

The 24 inherited Windows TLS failures and full Python discovery result (4,324
cases, 84 failures, 243 errors, 46 skips) remain unresolved; no TLS-specific retry,
certificate/native workaround, repinning or replacement checker. No redundant
full Python rerun for this unrelated SQL repair. Replay tuple and denied boundaries
are unchanged. Only reviewed source changes go to an explicit development branch;
no CI skip, merge, force push, release tag/dispatch, signing, publication, deployment
or repository feature/permission/visibility changes. One checkout, reused build
output and classified evidence; no local source-version copies or user-file cleanup.
Node/main API remains unconnected, only CRM is paused, live acceptance is pending.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round472

The previous actual hosted run 34116529590 (head 4805d6349168fa535ec1c7228fd3a570f0e8c319)
completed with failure. Its Linux recovery publish/help/artifact-validation step
passed, verifying round471 on the intended producer. Mandatory .NET tests did not:
Unit 5,415 = 5,390 passed / 21 failed / four skipped; Integration 4,771 = 3,903
passed / 861 failed / seven skipped. The retained console log contains 851 extracted
error-message blocks with `Incorrect syntax near 'QUOTENAME'`, a common schema
initialization failure, not 851 independent defects. CodeQL separately reports
that code scanning is not enabled; its requirement/settings remain unchanged.

This revision repairs the production `sql-server-schema.sql` LLM-default cursor:
build the Unicode dynamic DDL in a variable before `EXEC`, rather than passing
inline function expressions to `EXEC(string)`. Both `QUOTENAME` calls, all 12
constraint/column mappings, zero defaults, object/column/name existence guard,
transaction, cursor scope, permissions and fail-closed errors remain intact.
No parser/package dependency or workflow exception was introduced.

- Two new source-contract tests: red baseline one failed / one passed against the
  old production SQL; both passed after the SQL-only repair.
- Five actual SQL regression cases are defined (four theory rows plus one fact):
  fresh/repeated migration, missing 0/1/6/12 defaults, exact names/columns/zero
  values, stable existing constraint IDs and foreign-default collision rejection.
  Local SQL is not configured: discovery reports two skipped methods, zero
  executed SQL tests. These skips are not SQL engine acceptance. The normal hosted
  mandatory SQL job must prove the repair; no CRM or local SQL instance was used.
- Strict `--locked-mode --force` restore, Release build (zero warnings/errors),
  full-solution format and direct/transitive NuGet vulnerability audit passed.
  All 23 projects audited with no vulnerable rows; all 23 lockfiles unchanged.
- Full Unit: 5,417 total, 5,399 passed, 14 failed, four NotExecuted. All inherited
  5,415 (test name, outcome, error message) tuples match round471 exactly; only
  the two new passing source-contract cases were added. Protected catalog remains
  26 cases / 14 failures with unchanged source hash. Raw Unit exit 1 is retained.
- The same 68 scoped Integration cases passed with identical inherited tuples.
  The 24 inherited Windows TLS failures remain unresolved and were not retried.
- Selected Python workflow contracts: 188 total, 184 passed, four existing skips.
  Recovery/publication: 92 total, 91 passed, one existing skip. Existing NuGet,
  Replay, text/runtime, shell and Windows Kubernetes manifest Gates passed.

Before this SQL change, the entire 86-module Python release-validator discovery
was also run against clean head 4805d6349168fa535ec1c7228fd3a570f0e8c319: 4,324 tests,
84 failures, 243 errors, 46 skips, exit 1, no input drift. Failures include executable
contract drift, process-settlement source slicing and two Windows owned-process
cleanup errors. They are unresolved and were not hidden by the selected passing
suite. This SQL-only repair does not claim to fix those independent contracts.
No TLS/certificate/native-loader workaround or fail-closed hash/check bypass was
introduced. Full discovery was not redundantly rerun after this unrelated edit.

Source-only development-branch storage is separate from production approval.
No skip directive, force push, merge, tag, release dispatch, signing or deployment.
Replay, protected boundaries, one-checkout storage and classified artifacts remain
unchanged. Node/main API and live acceptance remain pending; only CRM is paused.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round471

Hosted round470 run 34112459707 is terminal failure: recovery dependency admission
failed and CodeQL again reported that code scanning is not enabled. No repository
visibility, paid feature, permissions or scanning requirements were changed.
The hosted diagnostic identified exactly four present fileVersion differences.
The reviewed producer is the workflow's ubuntu-24.04 SDK install, not our Windows
local build or an SDK container. See RECOVERY_DEPENDENCY_PRODUCER_CONTRACT.md.

This revision reviews one exact Linux target graph using the hosted full-graph
fingerprint and exactly four scalar substitutions. The Windows graph and all 14
mixed profiles remain rejected. All metadata fields, package hashes, dependency
edges, inventory/path checks, report-writing and publication gates stay enforced.
There is no OS selector, second accepted digest, normalization or bypass. The raw
hosted deps manifest was not downloaded; a matching digest does not prove origin.
The actual local Windows build still matches the historical graph and is not an
accepted substitute for this Linux production artifact.

- New producer-profile suite: 13 tests passed, including all mixed/absent/unknown
  metadata cases and unchanged-input/no-report rejection. Initial 12-method red
  baseline retained 30 failing assertions/subtests and two expected Linux-rejection
  errors; the report-delta regression was added afterward. The report schema is
  unchanged; only the actual deps hash and six-byte total-size increase differ
  from the previous canonical full-report golden.
- Recovery artifact/publication: 92 total, 91 passed, one existing symbolic-link
  skip. Python workflow contracts: 188 total, 184 passed, four existing symbolic-link
  skips. Skips are not passes. No workflow discovery or skip directive changed.
- Strict --locked-mode --force restore, Release build (0 warnings/errors), full
  solution --verify-no-changes format and NuGet direct/transitive vulnerability
  audit passed. Audit: 23 projects, no vulnerable rows; all 23 locks unchanged.
- Full Unit: 5,415 total, 5,397 passed, 14 failed, four NotExecuted. All inherited
  (test name, outcome, error message) multisets match round470 exactly. Protected
  catalog class remains 26 cases/14 failures and its source hash is unchanged.
- Same 68 scoped Integration cases passed with identical inherited tuples. The
  24 unresolved Windows TLS Integration failures were not retried; this is not a
  full Integration pass. Raw full-Unit exit 1 remains a failure, not a green Gate.
- Existing NuGet boundary, Replay, text/runtime and both shell Gates passed.
  Windows manifests: 56 valid, no invalid/errors/skips; kube-linter passed with no
  reports. All seven evidence lengths/hashes verified. Recorded commands show no
  execution-input drift.

Actual new hosted recovery admission must still be observed after source push;
local synthetic Linux-fixture tests are not that acceptance. No workflow commands,
lockfiles, signing/staging conditions, release dispatch or Replay tuple changed.
Node/main-API and live production acceptance remain pending. Only CRM is paused.
Source storage remains one checkout, no per-round source or binary backup copies.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round470

Actual hosted round469 production-ci run 34109279294 passed whole-solution
formatting and Release build, then rejected the isolated LLM token reservation
recovery dependency graph. Its retained artifact did not contain the failed deps
manifest; the local actual build still equals the reviewed fixture. CodeQL also
failed because Code scanning is not enabled. Neither failure is a passed Gate.

This revision adds bounded, deterministic fingerprints to the existing final
graph-hash rejection, without changing graph admission or reviewed hashes.
Only fixed reviewed library/output-file labels and hashes are emitted, never raw
metadata values, unknown keys or input paths. Output over 32 KiB falls back to a
summary and still fails closed. The valid fixture report remains byte-equivalent
under canonical hashing. This is diagnostic progress, not a repaired hosted
artifact or new acceptance checker. See `RECOVERY_DEPENDENCY_DIAGNOSTICS.md`.

- New diagnostic tests: 27 passed; retained red baseline had exactly 22 failures
  and 5 passes. Combined recovery artifact/publication: 79 total, 78 passed,
  one existing symbolic-link skip. Python workflow contracts: 188 total,
  184 passed and four existing symbolic-link skips, not passed.
- Strict `--locked-mode --force` restore, Release build and unrestricted
  whole-solution formatting passed. Build: 0 warnings, 0 errors. Direct/transitive
  NuGet vulnerability audit covered 23 projects with no vulnerable package rows;
  all 23 lockfile hashes are unchanged.
- Full Unit: 5,415 total, 5,397 passed, 14 failed and 4 NotExecuted. Every inherited
  (test name, outcome, error message) tuple matches round469 as a multiset.
  Protected SoftDeadlineContext tests remain 26 cases / 14 failures and the
  protected catalog source hash is unchanged. No .NET runtime source was edited.
- The same 68 scoped Integration cases passed with identical inherited tuples.
  The 24 unresolved Windows TLS Integration failures were not retried; this is
  not a full Integration pass.
- Actual NuGet boundary, Replay, text hygiene, runtime-state and both shell Gates
  passed. Windows Kubernetes Gate: 56 valid resources, 0 invalid/errors/skipped,
  no kube-linter findings. Seven evidence file lengths/hashes remain unchanged.
  Source inventories show no drift during recorded execution.

The real hosted graph fingerprints must be inspected after source push before
selecting a reproducibility fix. No signing, binary publication, deployment,
release dispatch, visibility/permission change, TLS workaround or CI skip was
performed. Replay is unchanged. Node/main-API connection and live production
acceptance remain pending. Only CRM integration is paused. Version storage policy
above is unchanged: one checkout, no per-round source/binary backup copies.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round469

The previous hosted round468 production-ci run 34106134572 reached container
initialization, SQL Server readiness, local-registry readiness and strict restore
success. Its validation job then failed at whole-solution `Verify formatting`:
391 WHITESPACE diagnostics in 38 files. The same unrestricted local command
returned exit 2 with exactly the same path/line/column/code diagnostic multiset.
The original failed results are retained, not replaced by a green retry.

This revision applies bounded whitespace edits to those 38 files (37 test files
and nested-loop indentation in AgentDiagnostics), without changing expressions,
workflow commands, dependency locks or the protected catalog source. Each file's
non-whitespace byte sequence is unchanged; that check alone is not a semantic
proof. See `SOLUTION_FORMATTING_COVERAGE.md` for scope and limitations.

- Whole-solution `dotnet format CodingAgent.slnx --verify-no-changes --no-restore`
  now passes locally with no scope or diagnostic narrowing and no source drift.
- 50 new actual-workflow/mutation cases enforce the reviewed executable format
  step in production-ci and release-image. The two existing prefix assertions
  now use the strict helper. Targeted result: all 52 cases passed. This bounded
  step-shape check is not a general YAML/shell parser or workflow acceptance.
- Strict `--locked-mode --force` restore and Release build passed: 0 warnings,
  0 errors. Direct/transitive NuGet audit covered 23 projects and returned no
  vulnerable package rows. All 23 lockfile hashes are unchanged.
- Full Unit: 5,415 total; 5,397 passed, 14 failed, 4 individually NotExecuted.
  All 5,365 inherited test-name/outcome/error-message tuples match round468 as
  multisets. All 50 new cases pass. Protected SoftDeadlineContext tests retain
  26 cases / 14 failures; the protected catalog source SHA256 is unchanged.
- The same 68 scoped Integration cases passed with identical inherited tuples.
  The 24 unresolved Windows TLS Integration failures were not retried. This is
  not full Integration acceptance or complete coverage of formatted test files.
- Python workflow/admission/runtime-state contracts: 188 total, 184 passed and
  4 existing symbolic-link skips, not passed. Actual runtime/release/production
  shell, NuGet boundary, Replay and text hygiene Gates passed.
- Windows Kubernetes render/schema/security Gate: 56 valid resources, 0 invalid,
  errors or skipped, and no kube-linter findings. Seven evidence files retain
  their recorded lengths/hashes. These are local checks, not live cluster tests.

The round468 hosted run is now terminal failure. CodeQL restore and instrumented
build passed, but SARIF analyze/upload failed because Code scanning is not enabled
for this repository. No paid setting, visibility, permission, workflow condition,
signing or scanning requirement was changed to bypass it. That repository-feature
blocker remains separate from formatting. This revision's actual hosted formatting
result must be observed after push; local/static success is not hosted acceptance.
No release workflow was dispatched. Node/main-API connection and live production
acceptance remain pending. Only CRM integration is paused.

**repository/local contract NOT passed; live production acceptance pending**

## Previous local verification: round468

This development revision replaces the two unavailable CI SQL Server image
references with the exact existing deployment-tooling CU26 release and digest.
Deployment image references, runtime code, SQL/TLS requirements, credentials,
workflow permissions, signing conditions and dependency lockfiles are unchanged.
See `CI_SQL_SERVER_IMAGE.md` for the official registry evidence and its limits.

- Actual hosted round467 run 34103329273 failed before checkout: the old SQL
  digest returned `MANIFEST_UNKNOWN`. Official MCR independently returned 404.
  The existing CU26 digest and explicit tag returned identical manifest bytes;
  the manifest and config hashes, lengths and linux/amd64 identity matched.
  Metadata checks are not a live image pull, signature or vulnerability scan.
- Four new actual-file regression cases cover the two SQL CI services and both
  existing Kubernetes SQL tooling references. Unfixed baseline: 6 tests, 4 passed
  and exactly the two new workflow cases failed. The two existing workflow
  assertions now require the full reviewed image identity rather than a prefix.
  The unchanged new test cases plus those two assertions now pass: 6 of 6.
- Strict `--locked-mode --force` restore and Release build passed, with 0 warnings
  and 0 errors. Direct/transitive NuGet audit covered 23 projects and returned
  no vulnerable rows. All 23 dependency lockfiles retain their prior hashes.
- Full Unit: 5,365 total; 5,347 passed, 14 failed and 4 individually NotExecuted.
  All 5,361 inherited (test name, outcome, error message) tuples match round467
  exactly as multisets. All four added tests pass. Protected catalog tests retain
  26 cases / 14 failures and the protected source hash is unchanged.
- The same 68 scoped Integration cases passed with unchanged tuples. The 24
  inherited Windows TLS Integration failures remain unresolved and were not
  retried. This scoped run is not a full Integration acceptance result.
- Relevant Python workflow/admission/runtime-state suites: 188 cases, 184 passed,
  4 existing symbolic-link skips. These skips are not counted as passed.
  Actual-file release/submission/shell/runtime-state contracts, NuGet boundary,
  Replay, text hygiene and formatting of the changed C# files passed.
- Windows Kubernetes render/schema/security Gate passed: 56 valid resources,
  0 invalid/errors/skipped and no kube-linter findings. These remain local
  checks, not Kubernetes cluster or SQL service acceptance.

The previous hosted round467 run reached terminal failure. CodeQL source checkout,
restore and instrumented build passed, but Analyze and upload CodeQL SARIF failed:
GitHub reported that Code scanning is not enabled for this repository. This is
an unresolved repository-feature blocker, not evidence that code scanning passed.
No scanning requirement, permissions, repository visibility or paid feature was
changed to bypass it. The new branch's hosted SQL pull/container initialization
and subsequent Gates must be observed separately after push; no remote success
is asserted by these local results. No release workflow was dispatched.

## Previous local verification: round467

This development revision hardens automatic `DotnetTool.TestAsync` project
admission: bounded no-follow reads, complete discovery before any dispatch,
DTD/external-resolver rejection, captured byte/tree limits, and sanitized errors.
Valid XML encodings, commands, durable identities and Replay remain unchanged.
See `TEST_PROJECT_DISCOVERY_ADMISSION.md` for scope and remaining limits.

- Original unfixed baseline: 100 tests, 60 passed and 40 intended failures.
  All 30 inherited scoped cases passed. Eight additional encoding controls were
  then added; all 32 positive encoding/marker cases passed before runtime edits.
- Targeted verification: 108 passed, including all 78 new cases; 38 recorded
  command/durable identities match the unfixed baseline.
- Strict restore used `--locked-mode --force`; build: 0 warnings, 0 errors.
  Direct/transitive NuGet vulnerability audit covered 23 projects and returned
  no vulnerable rows. All 23 lockfiles remain unchanged.
- The first full Unit run recorded 5,361 total: 5,342 passed, 15 failed and
  4 individually NotExecuted. It exposed an import-time `.gitignore` regression:
  runtime-state exclusion was no longer the final rule. Its original evidence
  is retained. The rule was moved back to the end; no test was weakened.
- Post-fix full Unit: 5,361 total; 5,343 passed, 14 failed and 4 individually
  NotExecuted. The multiset of all 5,283 inherited test names, outcomes and error
  messages matches round466 exactly. All 78 new cases pass. Protected catalog
  tests retain 26 cases / 14 failures and the protected source is unchanged.
- Runtime-state validation and both C# contract tests passed. The Python mutation
  suite ran 13 cases: 12 passed and 1 retained skip for unavailable symbolic-link
  creation. That skip is not counted as passed.
- The same 68 scoped Integration cases passed unchanged. The 24 inherited
  Windows TLS Integration failures remain unresolved and were not retried.
- Local NuGet boundary, Replay, text hygiene and Windows Kubernetes render/schema/
  security checks passed. Schema results: 56 valid, 0 invalid/errors/skipped;
  kube-linter reported no findings. These are not live cluster results.

The revision belongs on a non-default development branch without CI skip
instructions. A commit or push is not GitHub Actions acceptance; record actual
remote CI status separately. No release tag, force-push, artifact attestation,
production deployment, CRM integration, or local source-version copy is requested
by this version-storage change. Node-to-main-API and live production acceptance
remain pending.

## Previous local verification: round466

- Strict locked restore and build completed; build: 0 warnings, 0 errors.
- NuGet direct/transitive vulnerability audit covered 23 projects and returned
  no vulnerable rows. This is the recorded round466 result, not a new audit or
  a guarantee against vulnerabilities disclosed later.
- Targeted round466 tests: 201 passed, including 48 new admission cases.
- Full Unit: 5,283 total; 5,265 passed, 14 failed, 4 individually NotExecuted.
  Inherited failure outcomes were retained, not suppressed or retried to green.
- Scoped Integration: 68 passed. This does not cover the 24 unresolved inherited
  Windows TLS Integration failures.
- Local NuGet boundary, Replay, text hygiene, and Windows Kubernetes
  render/schema/security checks passed.
- Node-to-main-API connection and live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
  GHCR production acceptance are not complete. A successful Git push is not
  production or CI acceptance. Only CRM integration is paused.

Replay tuple (unchanged):

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

**repository/local contract NOT passed; live production acceptance pending**
