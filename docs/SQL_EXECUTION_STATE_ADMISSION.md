# SQL restored execution-state admission

SQL job/event restore rejects undefined enum codes in seven consumed runtime
and approval-control fields before returning the restored model:

- job `RunStatus` and `Request.ApprovalMode`;
- optional job `WaitState.Kind`;
- optional result `Status`;
- optional result approval `IntegrationMode` and nullable `DecisionPhase`;
- event `Progress.Status`.

The existing string-enum converter permits integer representations, including
undefined integers. Typed deserialization alone is not finite-domain validation.
Read-boundary `Enum.IsDefined` checks enforce each domain without changing the
shared writer or disabling legitimate numeric encodings.

## Compatibility and fail-closed behavior

Every defined value remains readable as a name, case-insensitive name, integer
or quoted integer. Null/omitted optional state, null decision phase, omitted
fields with defined defaults and ignored extensions remain compatible. This is
not required-member enforcement, cross-field lifecycle-consistency enforcement,
or global enum validation for every nested domain object.

Undefined numeric and quoted-numeric codes, including zero for the nonzero
wait-kind domain, now fail. Operators must investigate and repair such stored
data before retrying; restore does not rewrite, guess or normalize unknown
control states. Historical rows containing these invalid codes no longer restore.
Future enum additions require compatible reader rollout before writers persist
them; unknown numeric values are not forward-compatible control states.

Structured SQL row JobId, Status, cancellation, next-attempt and resource owner
remain authoritative, even if the overridden payload job Status is an undefined
integer. Existing row status, immutable retry-lineage, duplicate JSON admission,
null request/progress rejection and sanitized invalid-payload errors remain.
Parser errors and private values are not attached to the logger exception,
InnerException or exception data. Writer serialization, SQL/schema/procedures,
domain enum definitions and Replay identity are unchanged.

## Executable evidence and limitations

SqlServerExecutionStateAdmissionTests binds delegates to existing private
DeserializeJob/DeserializeEvent entry points on real read-only SQL store instances.
It neither opens SQL nor initializes the legacy file store. Frozen tests first
ran against unchanged production:269 new =58 failed/211 healthy passed, plus all
75 inherited SQL payload admission cases passed. All58 failures accepted unknown
numeric codes, after independent fixture decoding and healthy recovery projections
succeeded. No executable fixture correction was required. All defined members
across the seven fields have four legacy-encoding controls; optional shapes,
overridden authority and existing unknown-name rejection are covered.

The evidence verifier initially searched all TRX text and double-counted58
failure-summary output repetitions. It was corrected to inspect per-result StdOut
only:262 fixed healthy/recovery projections. A shell continuation also launched
four premature final-phase commands against unchanged production; the failed
target exactly matched red. Those attempts are retained and are not implementation
verification. Fresh unique labels are used after the fix; no frozen tests changed.
REPOSITORY_STATUS.md records actual final verification and inherited blockers.

No privilege bypass, remote compromise, SQL transaction/concurrency behavior,
file-provider policy, new payload byte/allocation budget or production deployment
acceptance is claimed. SQL job/event payload memory bounds remain an open gap.

## Primary references

Official dotnet/runtime v10.0.0 JsonStringEnumConverter.cs and System.Enum.cs were
retrieved over normal TLS; HTTP status, byte counts and SHA-256 are retained with
classified local evidence. They explain converter integer compatibility and
finite-domain validation, not the exact installed-runtime supply-chain identity.
The pinned local .NET executable tests establish the behavior under test.
