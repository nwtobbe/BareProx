# Migration services — source organization

This directory implements BareProx VMware → Proxmox migrations. This map describes the **source-only consolidation** (2026-11-11) and subsequent **namespace alignment** (2026-11-12). The consolidated declarations now live in namespaces matching their destination directories. Queue/wave semantics, database schema, DI registration and exposed API routes were intentionally not changed. Type identities do change when their namespace changes; dependent source and Razor references have been updated.

## Resolving pre-alignment CS0234 namespace errors (2026-11-12)

The 2026-11-12 consolidation changed **CLR namespaces** (not the names of these types). A caller compiled against an older `version2` source snapshot can report CS0234 for types that still exist:

| Previous qualified type | Current qualified type |
|---|---|
| `BareProx.Services.Migration.Planning.MigrationFormatPolicy` | `BareProx.Services.Migration.Planning.Policies.MigrationFormatPolicy` |
| `BareProx.Services.Migration.Planning.MigrationDiskMode` | `BareProx.Services.Migration.Planning.Policies.MigrationDiskMode` |
| `BareProx.Services.Migration.Planning.NativeMigrationConcurrencyPlan` | `BareProx.Services.Migration.Planning.Scheduling.NativeMigrationConcurrencyPlan` |
| `BareProx.Services.Migration.MigrationRecoveryEvidence` | `BareProx.Services.Migration.Recovery.MigrationRecoveryEvidence` |

Actual declarations are grouped in `Planning/Policies/MigrationRoutingPolicies.cs`,
`Planning/Scheduling/NativeMigrationScheduling.cs` and
`Recovery/MigrationQueueRecoveryEvidence.cs`. In the main BareProx application,
`MigrationNamespaceImports.cs` imports the folder-aligned namespaces for **unqualified**
uses. A `global using` does **not** rewrite hard-coded, fully qualified type names in
C#, Razor or external projects: update those names to the paths above.

Before interpreting a Visual Studio error from an older local checkout, ensure the
checked-out branch is `nwtobbe/dev_BareProx/version2` and includes the namespace
alignment and subsequent qualified-reference/Razor fixes. Review errors against the
actual current source path and line; if they persist after synchronizing sources,
inspect any generated Razor/IDE artifacts separately. Do not add duplicate old-namespace
enums or evidence types: they would create distinct CLR identities and could change
serialized migration mode, recovery or owner checks.

This is a source-reference troubleshooting note, **not** compilation proof. No build
or test was executed for the note.

## Area map

| Directory | Responsibility |
|---|---|
| `Database/` | Migration-store contexts, schema, safe cutover and data transfer |
| `Discovery/` | VMware and datastore inventory, guest reports and file scanning |
| `Execution/` | Queue playback, manual/automated worker orchestration and Proxmox execution |
| `Planning/` | Migration selection, schedules, per-VM plans, templates and wave planning |
| `Planning/Policies/` | Edit, formatting, routing and disk-mode policies |
| `Planning/Scheduling/` | Concurrency and dynamic queue planning, per-attempt pacing |
| `Planning/Templates/` | Migration template definitions, JSON representation and persistence |
| `OntapNative/` | Native ONTAP operations and retained execution/verification services |
| `OntapNative/Contracts/` | RAW/VMDK receipts, ownership and extent models |
| `OntapNative/Filesystem/` | Temporary disk output paths and staging file implementations |
| `OntapNative/Storage/` | NFS/ONTAP mapping and controller client/session factories |
| `OntapNative/Queue/` | Queued QCOW2 request construction and pinned source/target evidence |
| `OntapNative/Guards/` | Source integrity, QCOW2 preflight and pre-boot verification guards |
| `Recovery/` | Stopped jobs, safe queue removal, original-source revert and evidence |
| `Reporting/` | Migration timing and result notifications |
| `Safety/` | Shared safety/credential and HTTP transport helpers |

## Namespace map for the consolidated files

The following namespace registry documents **top-level types moved by the
2026-11-12 namespace alignment**. Each type now belongs to the namespace of
its physical directory. All included original namespace blocks in a grouped
file use the same destination namespace; legacy workers remain in their
original namespaces until reviewed separately. Existing callers are assisted
by `MigrationNamespaceImports.cs`; fully-qualified references must point
to these destination namespaces.

<!-- MIGRATION_NAMESPACE_MAP_START
Planning.Policies|MigrationPendingEditRevision MigrationQueueEditPolicy MigrationQueuedFormat MigrationBackend MigrationBackendSelection MigrationDiskMode MigrationFormatPolicy
Planning.Scheduling|NativeMigrationConcurrencyPlan NativeMigrationSlotCapacity NativeMigrationSlotAvailability NativeMigrationStartPacer NativeDynamicQueuePlan
Planning.Templates|MigrationTemplateNetworkRule MigrationTemplatePlan MigrationTemplateOptions MigrationTemplateJson MigrationTemplateStore MigrationTemplateQueueBinding
OntapNative.Contracts|VmdkMappedGrain VmdkGrainKind VmdkLayerMetadata ResolvedExtentKind ResolvedGuestExtent RawDiskLayout NativeVmdkQueueReceipt NativeRawQueueReceipt NativeRawOperationalProof NativeDiskCutoverOwnership
OntapNative.Filesystem|NativeRawAttemptPaths NativeQcow2AttemptPaths Qcow2SftpStagingFile Qcow2FileConversionStaging NativeDiskSftpStagingFile
OntapNative.Guards|NativeQcow2BootSourcePin NativeQcow2PreBootGuard NativeQcow2PublishedHeaderGuard NativeQcow2BatchPreflight NativeQcow2Preflight NativeQcow2DestinationStoragePreflight NativeQcow2DestinationMediaPreflight NativeQcow2LegacyOnlyAdmissionGuard NativeMigrationMetadata NativeQcow2CanonicalPathGuard NativeQcow2SourceFileIdentityGuard NativeSourceMetadataFingerprint VmdkChainStabilityGuard
OntapNative.Queue|NativeQcow2QueueRequestBuilder NativeQcow2QueuedWorkflowRequestFactory NativeQcow2QueuedWorkflowInputsFactory NativeQcow2QueuedNativeOptionsFactory NativeQcow2QueuedWorkflowRequestService NativeQcow2QueuedTargetEvidenceService NativeQcow2QueuedMountEvidenceService NativeQcow2QueuedSourceEvidenceService NativeQcow2QueuedDiskSourceParser NativeQcow2QueuedGuestCredentialService
OntapNative.Storage|NativeOntapRestClientFactory NativeOntapControllerSessionFactory OntapNfsLifVerifier OntapNfsMountDiscovery OntapVolumeJunctionVerifier ProxmoxNfsMountEvidenceReader ProxmoxMountInfoFetcher VerifiedOntapVolumePathMap
Database|MigrationStoreCutoverJournal MigrationStoreCutoverVerifier MigrationStoreOwnership
Discovery|GuestDiscoveryFact GuestDiscoverySection GuestDiscoveryAssessment GuestDiscoveryReceipt GuestDiscoveryOutcome GuestDiscoveryReportReader
Execution|ManualCloneWaveSourcePreflight ManualVmPowerPreflight
Recovery|MigrationRecoveryEvidence MigrationQueueRemovalEvidence MigrationRevertManifest MigrationRevertPriorAttempt
Safety|MigrationDnsRetry MigrationHttpReadRetry MigrationSnapshotHttpClient
MIGRATION_NAMESPACE_MAP_END -->

## Consolidation rules

- **Namespaced by physical directory (2026-11-12).** Consolidated namespace blocks now match the containing folder, for example `BareProx.Services.Migration.OntapNative.Storage` and `BareProx.Services.Migration.Planning.Templates`. The simple type names are unchanged, but their fully qualified CLR names have changed. Original `using` scopes stay in their individual labelled namespace blocks.
- `Services/Migration/MigrationNamespaceImports.cs` centralizes project-wide imports for the newly aligned namespaces, preserving unqualified references in existing workers and controllers. Full qualified references in C#, Program.cs and Razor templates were updated directly. This is **not** a backwards-compatible API for external consumers using the old CLR type names.
- **Migration algorithms, control flow, signatures' simple type names and constants are not intentionally altered.** Type-qualified references were updated because their CLR namespaces changed; this requires a compile review and regression validation. No persistent schema, queue behavior, guest operation or ONTAP workflow was intentionally modified.
- The filename markers (`// ===== OriginalName.cs =====`) preserve source navigation and code history.
- Do **not** merge durable ownership journals, active worker engines, ONTAP snapshot deletion code, cutover/rollback state machines, or GuestPrep execution solely to reduce file count. Those boundaries encode fail-closed recovery and irreversible-operation semantics.
- `BareProx.csproj` includes `Services/**/*.cs`, so new subdirectories remain included. The separately linked `Tools/MigrationDbTransferTool` migration schema bootstrap/transfer source paths were intentionally **not moved**; that tool uses exact `Compile Include` paths.
- **Scope:** the namespace alignment is deliberately limited to the **22 consolidated files that needed it** (16 new nested-folder files plus 6 consolidated helpers in Database, Discovery, Execution, Recovery and Safety). Other existing classes in these parent directories may still use earlier namespaces; moving those safely is a separate refactor because of linked utility projects, partial classes, persisted records and original worker boundaries.
- **Source-only:** no builds, tests, CI, deployment or live VM/ONTAP/Proxmox operation were run. Operator Visual Studio build plus controlled migration regression validation is required before production use.

## High-value regression checks for the operator

Normal (manual and automatic) queue admission, frozen dynamic waves, failed/paused/resumed migrations, RAW/QCOW2/VMDK conversion, source and destination NFS mapping, guest verification and NIC continuity, durable database ownership and attempt recovery, Shared-Wave disks-ready snapshot deletion, and original-source revert. Existing behavior should be equivalent but has not been compiled or validated in a running deployment.
