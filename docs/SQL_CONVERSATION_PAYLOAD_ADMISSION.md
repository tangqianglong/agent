# SQL conversation payload read admission

Updated: 2026-09-08 (round527).

## Proven local defect

The SQL conversation store previously deserialized persisted JSON with the shared
Web writer options.54executable cases demonstrated last-value acceptance of
repeated mapped properties across all nine ConversationEntry members: identical
or conflicting values, literal names, escaped names and case aliases. The final
values still matched the relational metadata, so those checks did not detect the
ambiguous input. Four parser failures retained JsonException as an inner exception;
two exposed a private unknown-property canary in their parser path. This is a
persisted read-admission and error-boundary defect, not evidence of a compromised
SQL server, authorization bypass or a proven remote attack.

Tests use the existing internal ReadStoredEntryAsync/IConversationPayloadRecord
seam: real production streaming, UTF-16-to-UTF-8 conversion, payload budgets and
deserialization, with an in-memory record and a connection delegate that must never
run. There is no SQL connection, installed infrastructure or simulated hosted proof.

## Read-only fix and compatibility

The store owns a private copy of the shared serializer options with
AllowDuplicateProperties=false. The typed deserializer rejects repeated mapped
members, including decoded escapes and case aliases. The shared codec, writer
options/bytes, SQL schema and stored rows are untouched. No extra DOM materialization
or custom property-name traversal is introduced. The original relational ID,
conversation ID, sequence and exact timestamp/offset checks remain mandatory.

JSON parser rejection keeps the existing identity-only InvalidOperationException
message but no longer attaches the private parser exception. Unknown IO and
cancellation exceptions retain identity; reader disposal still occurs on success,
parse failure and cancellation. This is not a global server/SQL/telemetry log privacy
guarantee, and the message still contains the existing relational identity.

This is deliberately a **mapped-property** contract, not a blanket JSON schema
policy: ignored future extensions, including duplicate ignored names and nested
ignored values, remain ignored and do not populate ConversationEntry. Singular
case/escaped aliases, quoted sequence numbers, null recipient, Unicode and escaped
content remain compatible. Malformed JSON and existing depth violations still fail.
No new unknown-member, required-member or nullability policy is claimed.

Streaming size/batch limits, clear-on-return temporary rentals, payload admission
capacity and six-times reservation constants are unchanged. Framework mapped-member
tracking has overhead; this change does not establish a new total-memory bound or
replace a production load/SQL acceptance test.

## Executable verification

The new fixture built and passed verify-only formatting without corrections before
being frozen. Executable red:89new=58failed/31healthy passed;70inherited payload
limit/snapshot cases passed. Construction and reader-ownership assertions run before
the new admission requirement.54failures were acceptance of repeated mapped
properties;4were retained parser exceptions. No tests changed after freeze.

Final checks must run SqlServerConversationPayloadAdmissionTests together with
SqlServerConversationPayloadLimitTests and SqlServerConversationPayloadSnapshotTests
twice, plus the unchanged canonical full suite. The new SqlServer fixture is included
by that existing selection; repeated target runs are not extra unique-test counts.
Repository status records final outcomes and inherited failures separately.

## First-party reference

Pinned official .NET Runtime v10.0.0 source:

- `https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializerOptions.cs`
- `https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/ReadStackFrame.cs`

The options contract limits duplicate enforcement to deserialization. The runtime
tracks mapped property identities and rejects reassignment when duplicates are
forbidden. These sources were retrieved with normal TLS (HTTP200); they explain
the mechanism, not the exact installed-runtime version. Actual local executable
results establish behavior. No package/runtime upgrade or transport workaround.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
Fourteen inherited Unit failures and real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/
GHCR acceptance remain unresolved.
