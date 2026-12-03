## 2026-12-05 — Selected Windows preparation and existing guest software

- For explicit automatic Windows plans, only capture source network settings when Preserve IP addresses is selected, and only capture source storage settings when Online disks is selected. Internal first-boot registration remains necessary for destination driver verification and temporary device cleanup, including the deferred Server 2012 R2 workflow. Historical bundled plans retain both captures.
- Existing QEMU Guest Agent and VirtIO package registrations are checked independently; valid agent service/executable and existing driver package skip their respective MSI. Install missing components, verify boot-critical SCSI readiness again, and ensure the agent starts automatically. Do not require the agent to be running on the VMware source; target runtime checks remain mandatory. Server 2012 R2 can reuse a complete installation only when its approved signed driver store payload and agent are verified; otherwise the approved bundled installer remains required.
- Storage capture records non-system/non-boot RAW disks separately without calling Get-Partition on them. They are excluded from identity-based online/partition reconciliation; never initialize or match them by size or disk number. The virtual disks themselves still migrate normally. Initialized GPT/MBR identity checks remain unchanged. Do not rerun an already failed original preparation attempt without supported recovery.

## 2026-11-18 — Mixed DHCP and static Windows NICs: false destination conflict (source-only)

- **Operator report:** Windows target guest has two NICs (one source DHCP, one source static). `Apply` failed before modification with `Destination Ethernet has unrelated IPv4 addresses: 192.168.56.100/24; use -ReplaceExistingIPv4 only with console access.` The result reported `ChangesMade=false`, `Actions=[]`. This does **not** prove whether `192.168.56.100/24` was actually DHCP-origin in the destination; inspect `Get-NetIPAddress ... | Select IPAddress,PrefixOrigin` for that.
- **Confirmed code defect:** `Get-IPv4Addresses` returns all live, non-APIPA addresses, while `$sourceIPv4` contains only the source's manual IPv4 entries. Preflight falsely classified an ordinary DHCP lease as unrelated. Validation of **all NICs precedes any apply**, so the DHCP NIC could stop the separately mapped static NIC too.
- **Fix:** Both the Windows Server 2016+ and Windows Server 2012 R2 distributed Guest Prep scripts now classify conflicting destination addresses by the actual live `PrefixOrigin`, excluding only `Dhcp`. Existing non-DHCP/manual/unknown-origin addresses remain guarded; `-ReplaceExistingIPv4` retains its explicit manual-address override for static source profiles only. With a DHCP source, the script never silently removes unrelated manual addresses, even if an override flag was provided. The source DHCP policy still enables DHCP and resets automatic DNS, while static-source configuration still applies the captured static addresses, routes, DNS and other NIC settings.
- **Safety:** No IPs were forcibly reused, no existing Windows guests modified, no guest scripts executed, no automatic replay or shutdown, and no builds/tests run. The operator must deploy the updated script and inspect actual destination assignment origin if a **non-DHCP** collision persists.

## 2026-11-07 — Automatic migration requires combined QEMU Guest Agent and drivers option

- The **Inject VirtIO SCSI** checkbox was removed from the Windows migration wizard and automatic Windows/Linux template editors. This is a **presentation change, not removal of SCSI preparation**. Selecting **Install QEMU Guest Agent and drivers** for automatic migration retains the internal `InjectVirtioScsi` operation ID, signed INF staging, Windows SetupAPI binding, independent `verify-scsi` check, and the subsequent full VirtIO drivers MSI plus QEMU Guest Agent MSI.
- Every **new Windows automatic** selected-operation plan now requires both the internal SCSI stage and the combined guest-software stage. The C# selection validator and the PowerShell `Read-Selection` guard reject an incomplete selection rather than allowing a source shutdown/cutover. Linux automatic selections continue using their existing required bundle, including guest-agent package installation/enabling and VirtIO storage preparation.
- **Installer failure is fatal, not a warning:** the Windows `guest-software` stage fails for MSI errors or when `DriverPackageInstalled` or `AgentServiceInstalled` is not verified after installation; parent `autoprep-result.json` is `Success=false`, and the native checkpoint blocks source shutdown and disk cutover. The Linux preparation script also exits nonzero if QEMU Guest Agent installation, binary verification or service enable fails. QGA runtime reachability on VMware is not used as pre-shutdown proof because the virtio transport becomes available on Proxmox; destination QGA checks remain separate.
- Existing **persisted operation IDs and order remain unchanged** for historical queue plan/fingerprint compatibility; the checkbox is merely hidden and the internal operation is supplied automatically when the mandatory combined option is selected. Previously saved templates without the mandatory combined operation must be edited/saved again before automatic application. The UI does not silently upgrade stored plans.
- Source-only; no compilation, tests, running Windows GuestPrep, migrations, VMware/ONTAP/Proxmox changes or deployments were performed. Successful destination boot is not inferred from pre-shutdown checks.

## 2026-11-07 — vioscsi service ImagePath rejected despite successful PnP binding (source-only path-format fix)

- **New operator evidence:** `autoprep-result.json` at `2026-11-07T17:54:35.4011663Z`, operations `InjectVirtioScsi` and `InstallGuestAgentAndDrivers`, failed `scsi` stage exit 1. Expanded report: `servicePresent=True`, `kernelDriver=True`, `bootStart=True`, `startOverrideClear=True`, `driverStore=True`, `criticalDatabase=True`, `phantomBinding=True` and `phantomInstancePresent=True`, but `imagePath=False`, `binaryLocation=Invalid`, `driverBinary=False`. No shutdown requested/initiated. This is an ImagePath classification/file-verification failure, **not evidence of PnP binding failure**.
- **Concrete source gap:** `Get-ScsiDriverImageState` only accepted `\\SystemRoot\\...`, expanded system-root variables and absolute Windows-owned paths. Windows kernel driver `ImagePath` can legitimately be **SystemRoot-relative** (e.g. `system32\\drivers\\vioscsi.sys`). The verifier incorrectly marked that form invalid and never checked its actual binary. The operator has **not provided the raw service ImagePath**, so it is not yet proven this is the form responsible on the reported VM; other unexpected paths remain safely rejected.
- **Source commit:** [`1d8499fc7af9e9e32bd46900a47b5a3419033fb6`](https://github.com/nwtobbe/dev_BareProx/commit/1d8499fc7af9e9e32bd46900a47b5a3419033fb6) in `nwtobbe/dev_BareProx/version2`. Recognize `System32\\`-prefixed **relative-to-Windows-root** service paths, but keep the **same exact allowlist** of `System32\\drivers\\vioscsi.sys` or `System32\\DriverStore\\FileRepository\\vioscsi.inf_amd64_<hex>\\vioscsi.sys`; require `File.Exists` on the resolved Windows-owned file. Expose non-secret `DriverImagePathForm` / `imagePathForm` so future diagnostics distinguish `WindowsRooted`, `WindowsRelative` and `Unrecognized`. No arbitrary relative path, staged payload, untrusted symlink bypass, altered boot-start requirement, PnP relaxation or cutover.
- **Read-only operator verification:** capture the exact current value (and registry value kind) via `Get-ItemProperty -LiteralPath 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\vioscsi' | Select-Object ImagePath,Type,Start` on the original VMware guest. Do not edit the registry, run GuestPrep again against already failed migration attempts, restart the guest for this check, or clear retained queue claims. If ImagePath is an unexpected format, retain the failure and evaluate that exact value rather than accepting a generic wildcard.
- **Validation state:** source committed only; no build, tests, VMware/Windows guest actions, driver install, application run, CI, or deployment by assistant. Working target boot remains unproven.

## 2026-11-07 — Repeated scsi stage exit 1: fail-closed PnP/service preflight, now identifies failing prerequisites

- **Operator evidence (2026-11-07T17:43:16Z):** `autoprep-result.json` from automatic Windows GuestPrep, `SelectionVersion=2`, operations `InjectVirtioScsi` and `InstallGuestAgentAndDrivers`, contains `Success=false`, `scsi=failed`, exit 1: `vioscsi is not installed and bound by Windows PnP; refusing boot-start registry changes.` `ShutdownRequested=false`, `ShutdownInitiated=false`. The later guest software stage was not started. Other VMs reportedly failed in the same stage; this input contains no per-OS field or exact individual cause.
- **Narrowed source control flow:** `Prepare-Scsi` already passed PnPUtil's allowed exit and `Get-PublishedScsiInf` before reaching `Set-ScsiBootStart`. The guard requires all six read-only prerequisites: vioscsi service exists, driver binary exists at the registered Windows-owned location, service Type=1, registered ImagePath is acceptable, signed OEM INF is published, and SetupAPI-installed phantom device is bound. The generic exception did **not** identify which prerequisite failed. Do not assume an INF import or Code 31 proves the entire driver is boot-ready.
- **Diagnostic-only source commit:** [`8f7c46356540e2d03b52f91c8fff6d1b15ef114f`](https://github.com/nwtobbe/dev_BareProx/commit/8f7c46356540e2d03b52f91c8fff6d1b15ef114f) on `dev_BareProx/version2`. `Set-ScsiBootStart` reports exact missing prerequisite labels and the existing non-secret SCSI state details. Read-only `Get-ScsiState.Message` now includes service presence and whether a matching phantom instance was found. No binding accepted without SetupAPI, no registry bypass, no loosened gate and no automatic restart/retry/shutdown.
- **Read-only investigation for the already failed source:** preserve original `C:\ProgramData\BareProx\Staging\autoprep-scsi.json`, `autoprep-result.json` and `C:\Windows\INF\setupapi.dev.log`. Review the existing `HKLM:\SYSTEM\CurrentControlSet\Services\vioscsi` `ImagePath`, `Type`, `Start` and optional `StartOverride` and matching `ROOT\VIOSCSI` device/class binding, without manually registering/rebinding devices or changing source power state. The exact original cause requires these values; a future diagnostic on a **new, independently approved attempt** will be more specific.
- No builds, tests, guest execution, migration replay, deployment or infrastructure operations performed by the assistant. Source requires operator-controlled validation.

## 2026-11-07 — Server 2025-only VirtIO SCSI binary-location regression (source fix)

- **Operator environment correction:** Windows Server **2016, 2019 and 2022** now successfully complete migrations **when installing the QEMU guest agent and full VirtIO drivers**. The remaining reproduction is **Windows Server 2025**; the previously supplied SetupAPI snippet (vioscsi.inf imported as oem9.inf, phantom ROOT\VIOSCSI\0000 Code 31 at 09:06) is from the Server 2025 guest. It may predate the later 17:48 failed attempt; do not conflate timestamps or treat Code 31 as proof of real-PCI boot failure.
- **Confirmed source regression for 2025, independent of the unobserved original exception:** the repo's 2k16, 2k19 and 2k22 vioscsi.inf packages all use DestinationDirs = 12 and ServiceBinary = %12%\vioscsi.sys, which installs/runs from %SystemRoot%\System32\drivers. The shipped 2k25 vioscsi.inf instead uses DestinationDirs = 13 and ServiceBinary = %13%\vioscsi.sys, which runs directly from the Windows Driver Store package (System32\DriverStore\FileRepository\vioscsi.inf_amd64_<hash>\vioscsi.sys). The new PowerShell Get-ScsiBootServiceState incorrectly required *every* server's service ImagePath to end in System32\drivers\vioscsi.sys and tested only that location for BinaryPresent. A properly installed Server 2025 DIRID 13 service therefore fails that verification, even after Windows imports the signed INF. The previous C# GuestPrep EXE did not use that hardcoded binary-path requirement.
- **Code fix:** [commit 217faa6cb14f06a763545174b006b6fdcdeecf03](https://github.com/nwtobbe/dev_BareProx/commit/217faa6cb14f06a763545174b006b6fdcdeecf03) in nwtobbe/dev_BareProx version2. Get-ScsiDriverImageState accepts only two constrained Windows-owned service ImagePath locations: System32\drivers\vioscsi.sys (DIRID 12) or System32\DriverStore\FileRepository\vioscsi.inf_amd64_<hex>\vioscsi.sys (DIRID 13). The file must actually exist at its service location. Read-only SCSI output includes DriverBinaryLocation. The change never copies or creates a driver file and never trusts source-staged driver bytes as installed evidence. Existing signed driver store, Type=1, Start=0, StartOverride, SetupAPI-backed PnP binding, critical device IDs and fail-closed cutover gates remain intact. This fixes a **confirmed 2025-specific source defect**; the original failure's exact exception and successful target boot remain **unconfirmed without independent operator validation**.
- **Microsoft primary references:** [Run From Driver Store](https://learn.microsoft.com/en-us/windows-hardware/drivers/develop/run-from-driver-store) and [Using Dirids](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/using-dirids). Driver Store staging success and a synthetic ROOT phantom Code 31 alone are not proof of actual Proxmox boot readiness.
- **Read-only source check on Server 2025:** inspect HKLM:\SYSTEM\CurrentControlSet\Services\vioscsi ImagePath, Start and Type, and the optional StartOverride subkey. Do not auto-retry the failed queue attempt, uninstall VMware Tools or power off the original source. A newly authorized disposable attempt should preserve the precise autoprep-scsi.json.Message if another failure remains.
- No builds/tests, PowerShell execution, guest actions, CI or deployment.

## 2026-11-07 — Read-only SetupAPI evidence: published vioscsi, synthetic ROOT start failed

- Operator captured `C:\Windows\INF\setupapi.dev.log` lines ~22983–23027 on a VMware Windows guest: at **2026-11-07 09:06:23**, signed `vioscsi.inf` **was successfully imported** to the Windows Driver Store as `oem9.inf`, version `100.103.104.30200`, catalog `oem9.cat`, with import exit `0x00000000`. `Unable to find any matching devices` followed; a VMware guest does not expose a real VirtIO PCI controller.
- At **09:06:24**, the synthetic `ROOT\\VIOSCSI\\0000` failed to start with **CM_PROB_FAILED_ADD (0x1f, Code 31)** and problem status **0xC000000E**. A fabricated ROOT instance does not have actual PCI hardware backing it; this failure cannot by itself prove or disprove Proxmox first boot readiness. Microsoft's SetupAPI install model allows the installation and device-start outcomes to differ. The application must continue requiring genuine staged INF, on-disk vioscsi SYS, service boot start, proper PnP registry binding and critical device IDs, while NOT requiring the synthetic ROOT device to operate like an actual PCI controller.
- **Chronology warning:** this SetupAPI excerpt is from **09:06**, while the known queue **306** `scsi` child failure manifest is from **17:48:11 local** the same day. There is not yet evidence that the shown log events belong to that failed queue attempt. Do **not** claim Code 31 caused its `prepare-scsi` exit 1. Seek the 17:48 window in SetupAPI and/or the current read-only service/driver/phantom binding state.
- The original PowerShell failure-output regression is already fixed in source-only commits `752473b8`/`5f7c7317`; a *new authorized disposable attempt* will preserve its exact `autoprep-scsi.json.Message`. No blind relaxation to the old EXE's possibly false-positive prepared status, no guest actions on the failed attempt, no build/test/deploy.

## 2026-11-07 — PowerShell versus EXE: child SCSI failure report was lost (confirmed source regression)

- **Operator's original VMware-source report** `C:\ProgramData\BareProx\Staging\autoprep-result.json` for Windows queue **306**: `Success=false`, `SelectionVersion=2`, operations `InjectVirtioScsi` and `UninstallVmwareTools`, phase `Prepare`, first stage `scsi` with **exit 1**, `Message="No valid fresh result."`. `ShutdownRequested=false` and `ShutdownInitiated=false`. VMware Tools uninstall **did not run**. This confirms the child `prepare-scsi` failed before the parent could read its stage file. The underlying driver/SetupAPI exception was not present in this evidence.
- **EXE vs PowerShell regression found in checked-in source:** the original `BareProx.GuestPrep/Program.cs` `catch` called `Emit(output, ... e.Message)` on exceptions. The PowerShell port's top-level `catch` called `Write-Result ... $null`, ignoring `--output`. The outer `Invoke-AutoPrep` did not consume child stdout/stderr and therefore replaced a real failure with `No valid fresh result.` This is **proven diagnostic regression**, not yet proof of the actual storage driver failure.
- **Source-only fix:** [`752473b8a7fa780d6f20b269036b865772185eff`](https://github.com/nwtobbe/dev_BareProx/commit/752473b8a7fa780d6f20b269036b865772185eff), followed by [`5f7c7317e1b2fae258ed92fb322c679eb6a6cb77`](https://github.com/nwtobbe/dev_BareProx/commit/5f7c7317e1b2fae258ed92fb322c679eb6a6cb77) on `dev_BareProx/version2`. The PowerShell dispatcher writes a failure-only `{ Success:false, Prepared:false, Message: ... }` to its requested `--output` file, as the EXE did; if the output file cannot be written it emits the failure to stdout. The parent `Run-Stage` distinguishes child-process launch failures, malformed/absent stage results, and successful readback; it includes bounded child stderr or old-style stdout error if no file was produced. These paths **never** turn a failure into `Prepared=true`, and the existing one-way source-shutdown / cutover gates remain intact.
- **Important remaining difference in storage behavior:** the former EXE used direct phantom Enum/Class binding on newer servers and accepted service Start=0–3. The newer PowerShell SCSI logic requires SetupAPI driver binding on all supported servers, signed staged package, on-disk `vioscsi.sys`, boot-start service and clear `StartOverride`. This is deliberately stricter because the old EXE could report `Prepared` before driver boot-readiness was proven. These stricter checks are possible sources of a *real* new failure, but the current manifest cannot distinguish which condition caused it. **Do not relax them merely to regain an exit-0.**
- **Operator next step without re-running the failed attempt:** preserve existing VMware-source staging and review read-only `C:\Windows\INF\setupapi.dev.log` (if device setup was reached), `vioscsi` service/Driver Store/phantom state. For any *new, independently authorized* disposable lab attempt using updated source, read `autoprep-scsi.json.Message`; the parent `autoprep-result.json.Stages[].Message` should mirror that reason. Existing queue 306 is failed/ownership retained; do not automatically retry, uninstall Tools, power off VMware source or perform cutover based on this report.
- Source changes **not built or tested**, no PowerShell execution, infrastructure actions, CI or deployment.

## 2026-11-07 — Initial GuestPrep failure must identify the failed stage

- **Incident:** 2026-11-07 17:48:18 +01:00, migration queue **306** stopped in `NativeQcow2WindowsNativeCheckpointService.PrepareAsync` with the unhelpful exception `Windows initial GuestPrep receipt is incomplete.`; independent queue **304** reached Done. This is a pre-shutdown Windows GuestPrep failure, not an ONTAP conversion or destination boot failure.
- **Source review:** `NativeWindowsGuestPrepOutputReader.ReadInitialAsync` already validates VMware guest process PID, identity, timestamps, and requires guest `autoprep-result.json` `Success` to agree with the original process exit code. A normal unsuccessful GuestPrep stage can thus reach the final guard with a **nonzero original process exit code**, which previously produced the generic “receipt incomplete” message. The specific failed stage/exit code is **not present in the submitted host log** and cannot be inferred.
- **Fix:** [`62639cdcc79ee764dd9e1edd5e573da4c630bdf2`](https://github.com/nwtobbe/dev_BareProx/commit/62639cdcc79ee764dd9e1edd5e573da4c630bdf2) on `dev_BareProx/version2` reports the first failed stage (such as `scsi`, `verify-scsi`, `guest-software`, `network-capture`, `storage-capture` or `firstboot`) with both its exit code and the original VMware process exit code. A failure before any stage is identified separately; a truly malformed identity/timestamp receipt retains a distinct error. This **does not** weaken GuestPrep gates, mark a failed stage as passed, retry guest mutations, or authorize shutdown/cutover.
- **Diagnosis of the existing stopped attempt:** inspect the **queue item 306** `NativeWindowsGuestPrepOutput` log/serialized stage outcome, and on the original Windows VMware guest `C:\ProgramData\BareProx\Staging\autoprep-result.json`. Inspect the corresponding `autoprep-scsi.json`, `autoprep-verify-scsi.json`, etc. **only if present**. Do not restart the same attempt or modify the source before inspecting its state; ownership is retained for manual reconciliation.
- No builds, tests, PowerShell execution, VMware/vCenter, Proxmox, ONTAP or deploy actions performed.

# Windows GuestPrep: one PowerShell script

Status: **single-file runtime connected in source; unbuilt and untested**.

Download/stage only `wwwroot/downloads/Invoke-BareProxGuestPrep.ps1`. It contains
all command handlers, capture/restore/cleanup helpers, native SetupAPI bridge,
JSON validator, first-boot templates and third-party notices. The old component
`.ps1` directory has been consolidated; names in the command table below are
embedded section names for source navigation, not runtime file dependencies.

Windows Server 2012 R2 has its own edition in `wwwroot/downloads/windows2012r2/`:
`Invoke-BareProxGuestPrep.ps1` (PowerShell 4.0, read-only SetupAPI fallback for
`Get-PnpDevice`, deferred-VirtIO two-boot route; refuses any other Windows
version) and `Invoke-BareProxLegacyWindowsVirtio.ps1`. The server stages the
edition under the same guest file name, so guest paths are identical. Changes
for Server 2016 and newer go in the main script only; changes for 2012 R2 go in
the `windows2012r2` copy only.

No source generator or helper compilation/publish step is needed. Edit this
single source file directly. Small native/JSON bridges still use in-memory
Add-Type on Windows; no preparation EXE or guest .NET 10 is required.

Capture/maintenance commands execute fixed embedded scriptblocks in child
instances of the same file. No helper scripts are extracted to disk. This keeps
independent process exit codes, confirmation behavior and operation deadlines.
First-boot task scripts are still generated inside the guest as part of migration;
they invoke this single entry point and retain nonce/path/template verification.

Driver INF/SYS/CAT files, both driver/agent MSI installers and the per-VM MAC
map remain separate data. Both legacy and native staging transfer the script
from the downloads root. The exact hash manifest is now seven files: this PS1,
two MSIs, three driver files and the MAC map. The single script hash covers all
embedded code/templates/notices. Old manifests naming an EXE or the previous
multi-file script package are rejected; neither is silently upgraded.

Requires elevated x64 Windows PowerShell 5.1 for modifying operations.
**Automatic Windows GuestPrep supports only Windows Server 2016, 2019, 2022 and 2025.**
Windows Server 2012 R2 is not supported by automatic GuestPrep and is rejected
by the active PowerShell SCSI preparation and verification commands. The
**manual migration route remains available for 2012 R2**: it does not run
automatic GuestPrep and lets the operator select SATA disks and optionally
mount a VirtIO driver ISO. Manual import availability is not a guarantee that
an unprepared guest will boot from a VirtIO SCSI disk. Older 2012 R2 utilities,
driver payloads and incident notes remain historical references.

## Completed implementation steps

1. Extracted existing network capture, network restore, storage capture/restore,
   VMware cleanup and full first-boot scripts without changing their bodies.
   Original extracted sources and provenance are retained in Git history.
   Preserve upstream MIT notices, now embedded in the single script.
2. Ported SCSI state checks, OEM INF discovery, dummy ROOT/VIOSCSI controller,
   legacy pnputil/SetupAPI binding, modern class binding and critical database
   checks. Actual target boot remains independently verified by the server.
3. Ported software installation and independent verification, no-reboot MSI
   behavior, unique result files and partial-install refusal.
4. Ported automatic preparation/finalization, canonical operation dependencies,
   phase and stage evidence, original selection validation, PID-bound progress,
   optional Tools warnings and scheduled shutdown only after required checks.
5. Ported full first-boot generation and task registration. Generated stages run
   the PowerShell entry point in child processes and retain existing storage,
   network, phantom cleanup, task/status and work-directory safeguards.
6. Ported network-only nonce-bound plan generation, readback, task registration
   without overwrite, exact XML action/SYSTEM/boot-trigger inspection, and
   retirement with static network evidence and independent COM absence proof.
7. Ported read-only static/DHCPv4, IPv6, source NIC GUID continuity, global/NIC
   DNS suffix/devolution, WINS/NetBIOS/MTU and route checks. Missing/ambiguous
   evidence fails. Configuration-only mode sends no DNS/TCP/HTTPS probes.
8. Ported bounded DHCP DNS and explicit site diagnostics. DNS questions remain
   fixed `localhost.` A/IN and bind the mapped DHCP lease. Site diagnostics
   require exact approved policy hash/nonce and targets; no guessed endpoint,
   address fallback, application payload or authenticated readiness claim.
9. Added strict bounded JSON validation before evidence conversion, including
   duplicate/case-aliased keys, exact field types and singleton array handling
   on Windows PowerShell 5.1. Native interop and JSON validation use small
   in-memory Add-Type bridges; no separate compiled application is launched.
10. Updated both application staging paths, exact payload hash inventory,
    source process launches and QGA evidence/task calls to the scripts.

## Command mapping

| Existing command(s) | Embedded section |
| --- | --- |
| prepare-scsi / verify-scsi / prepare-all | Scsi.ps1, NativeDevice.ps1, Software.ps1 |
| install-guest-software / verify-guest-software | Software.ps1 and entry-point independent checks |
| capture-network / verify-network-capture | Capture-Network.ps1, NetworkEvidence.ps1 |
| capture-storage / restore-storage | Capture-Storage.ps1, Restore-Storage.ps1 |
| restore-network | Restore-Network.ps1 |
| detect-vmware-tools / uninstall-vmware-tools / disable-vmci | Manage-VMware.ps1 |
| cleanup-vmware / cleanup-guestprep / remove-vmci-package | Manage-VMware.ps1 |
| autoprep / autoprep-selected | AutoPrep.ps1, Selection.ps1 |
| generate-postmigration / verify-postmigration-network-plan | FirstBoot.ps1 and FirstBoot.template.ps1 |
| generate-d4-network-firstboot / verify-d4-network-firstboot | D4Tasks.ps1 and D4Network.template.ps1 |
| register-d4-network-task / verify-d4-network-task | D4Tasks.ps1 |
| retire-d4-network-task / verify-d4-network-task-retired | D4Tasks.ps1 with independent evidence |
| verify-d4-network-firstboot-result | D4Evidence.ps1 (static IPv4) |
| verify-d4-dhcpv4-firstboot-result | D4Evidence.ps1 (lease observation) |
| verify-d4-dhcpv4-policy / verify-d4-dhcpv4-final-policy | D4Evidence.ps1, D4Probes.ps1 |
| verify-d4-network-configuration | D4Evidence.ps1 (local configuration only) |
| verify-d4-source-network-configuration | D4Evidence.ps1 (source MAC/GUID continuity) |
| verify-d4-site-readiness | D4Evidence.ps1, D4Probes.ps1 (operator-only TCP diagnostic) |

## 2026-11-07 — Restore source network adapter configuration (source only)

Windows GuestPrep already records per-MAC network configuration in the original
`network.json` schema v1. The single-file PowerShell guest helper now applies
additional **portable** settings to the destination NIC identified by the pinned
source-to-destination MAC map during first boot:

- Preserve **IPv6 enabled/disabled** (Windows `ms_tcpip6` binding), IPv6 DHCP
  and router-discovery modes, IPv6 MTU and automatic/manual interface metric.
  Only copy manually configured IPv6 unicast addresses and explicitly
  configured default gateways; auto-generated link-local, SLAAC, RA routes
  and DHCP leases are rediscovered rather than cloned.
- Preserve IPv4 DHCP/static IP/default gateway/DNS/MTU (existing behavior)
  and now capture/apply automatic vs manual interface-metric policy.
- Restore the connection-specific DNS suffix, address registration and
  suffix registration flags for each mapped adapter.
- Restore supported **Windows inbox adapter checkboxes** when both source and
  target have the component: `ms_msclient`, `ms_server`, `ms_pacer`,
  `ms_lldp`, `ms_lltdio`, and `ms_rspndr`. Missing source/target
  components are not installed or assumed equivalent; destination absence
  is recorded as a warning for operator review. IPv4 protocol binding
  (`ms_tcpip`) is required by this workflow and is **never disabled**.
- IPv6 DNS servers are copied with static IPv4 DNS when IPv4 is static.
  For DHCPv4, GuestPrep will **not override DHCP-provided DNS** merely to
  force IPv6 DNS; mismatches are visible as warnings/manual remediation.
- Source WINS/NetBIOS, global DNS suffix/devolution, non-default routes,
  advanced driver registry properties, VLAN identifiers, NIC GUID/index
  and VMware-specific bindings remain **captured for review**, not blindly
  replayed onto a different VirtIO adapter or computer-wide stack.

The existing result `Mappings`, `Actions`, `Warnings` and `Errors` record
what was planned and changed. A fresh boot-stage check now examines the
IPv6 binding, Windows inbox bindings, per-connection DNS policy, IPv6 mode,
manual addresses, gateways and static DNS. Read-only D4 source/target network
evidence checks the portable binding states independently. The restoration
is **not an atomic rollback**: a failed setting can leave partial changes, so
use Proxmox console and inspect result warnings. Binding changes may restart
NICs and disconnect network sessions.

The exact capture schema and MAC-map identity remain unchanged, and all
existing saved network evidence/ownership guards remain authoritative.
This only affects the already-selected Windows GuestPrep network-restore
operation. No extra external network probes, new guest operations or
automatic retries were introduced. Source commits on `version2`:
`5b484ca`, `2a3c0d7`, `325c3a4`, `de7e670`, `60931e5`,
`d18978b`, `29db14b`, `fced443`.

**Unbuilt and untested by the assistant.** Before live use, validate on
disposable Windows 2016/2019/2022/2025 guests including IPv6 enabled/disabled,
static/automatic IPv6, multiple NIC MAC mappings, manually configured DNS
suffix/metrics and shared bindings, DHCPv4 mixed with IPv6 DNS, old staging
manifests, warnings and partial failure/recovery. Do not restage an active
migration attempt to take up this change.

## 2026-11-07 — Windows INACCESSIBLE_BOOT_DEVICE preparation hardening

**Source-only investigation and fix; lab outcome not yet known.** The operator
reported frequent random INACCESSIBLE_BOOT_DEVICE failures since replacing the
GuestPrep executable with the single PowerShell entry point. *Driver-only*
selection failed in every observed VM; one Windows Server 2016 failed even
with both guest software installers selected. Existing `result.json` indicated
successful driver installation, but did not independently prove a bootable
destination.

### Source findings

The original PowerShell `Get-ScsiState` accepted vioscsi service
`Start=0,1,2,3` as prepared. Only **Start=0** is boot-start; 1-3 are
insufficient to certify the boot controller. It neither checked a
`StartOverride` that disables boot loading nor verified the installed
`%WINDIR%\System32\drivers\vioscsi.sys` and exact kernel-driver
service identity. Modern Windows Server builds used direct
`Enum\ROOT\VIOSCSI` and `Control\Class` registry writes, which can
appear like a complete phantom driver binding even without a successful
SetupAPI installation. The CriticalDeviceDatabase check included the
legacy `DEV_1004` controller but not modern `DEV_1048` (both appear in
the staged Red Hat vioscsi INF). These are concrete verification gaps;
the exact cause of each observed BSOD needs guest/Proxmox evidence.

Source commit `801c37aa20b9be3c241f151d7e80ac23fda15272`
on `nwtobbe/dev_BareProx/version2`, modifying only
`wwwroot/downloads/Invoke-BareProxGuestPrep.ps1`:

- Accept PnPUtil exit **259** (no matching device / newer driver already present) on every modern Windows Server **only if** a vioscsi OEM INF was independently published. The VMware VM has no actual VirtIO controller yet; subsequent Windows SetupAPI installation and boot checks are still mandatory. Exit 3010 (reboot required) is not silently treated as boot-ready. Source `574d9f0`.
- Require the signed vioscsi package in the Windows Driver Store **and**
  a matching synthetic SCSI controller bound by **Windows SetupAPI on
  every supported Windows Server**. Do not manufacture fake
  `Enum`/`Control\Class` success on modern builds.
- Verify an actual installed `vioscsi.sys`, a kernel driver service
  whose image resolves to `System32\drivers\vioscsi.sys`,
  `Start=0` (boot), and an absent/zero, well-formed `StartOverride`.
  Only after driver staging and real SetupAPI binding may preparation
  restore a verified `vioscsi` service's boot-start configuration.
  Unrecognized registry layouts fail closed instead of modifying other
  drivers. Changes are flushed to the Windows registry before VMware
  shutdown.
- Configure and verify original legacy `PCI\VEN_1AF4&DEV_1004` and
  modern `PCI\VEN_1AF4&DEV_1048` full/short critical device identities.
- Recheck the VirtIO SCSI boot state **after the VirtIO/QEMU guest software MSI installation**, too. A driver MSI can change a service or StartOverride. With a still-verified driver and SetupAPI association, repair only its boot-start configuration and recheck; otherwise fail before cutover (source commit `8a5a78e`).
- Preserve existing `Prepared` result and first-stage contract, but
  include separate fields such as `DriverBootStart`,
  `DriverStartOverrideClear`, `DriverBinaryPresent`,
  `DriverStorePublished`, `KernelDriverService`,
  `PhantomBindingVerified` and detailed diagnostics. Incomplete
  boot readiness now blocks queue cutover (for driver-only **and**
  driver+guest-agent selections) instead of reporting success.
- The Driver Store is already populated by Windows `pnputil /add-driver`.
  **Never copy driver files directly** into `FileRepository`.
  The MSI route remains optional; installing QEMU Guest Agent is not a
  prerequisite for a correctly installed VirtIO boot-storage driver.

### Operator acceptance / troubleshooting

For a fresh, disposable Windows 2016/2019/2022/2025 source:
capture `autoprep-scsi.json`, `autoprep-verify-scsi.json`,
`autoprep-result.json`, the original `result.json` (if applicable),
`%WINDIR%\INF\setupapi.dev.log` around driver installation,
`pnputil /enum-drivers` and read-only registry values
`HKLM:\SYSTEM\CurrentControlSet\Services\vioscsi` including
`StartOverride`. After cutover inspect Proxmox `qm config VMID`,
particularly root disk `scsi0`, storage controller model and boot order.
Also record firmware (BIOS/UEFI), boot partition and any RAID/BitLocker
involvement. Compare successful full MSI vs failed driver-only routes.

This is a **source hypothesis and preventative gate**, not confirmation
of which of these issues caused an individual 0x7B. The new checks do
not prove the destination guest has booted and may reject a source whose
published driver is genuinely incomplete. Do not re-stage an existing
in-flight/owned attempt. No builds, tests, PowerShell execution, Windows
VM, deployment or CI jobs were run.

## 2026-11-07 — Windows Server 2012 R2: manual allowed, automatic GuestPrep unsupported

Operator clarified that **Windows Server 2012 R2 is outside automatic migration
and GuestPrep support**, but the manual migration route still accepts it without
running automatic guest preparation. This distinction corrects earlier
wording that implied no migration route exists for 2012 R2.
Source commit `5067661a5f909062f22c6af77ed3331bb4d17059` removes the
build-9600 `pnputil -a` path from the active single-file Windows GuestPrep
and rejects unsupported OS builds in both SCSI preparation and SCSI
verification. Supported target Server builds are 14393 (2016), 17763
(2019), 20348 (2022) and 26100 (2025). No legacy OS is admitted
because a standalone historical utility or driver directory exists.

The PowerShell SCSI boot regression investigation and controlled acceptance
plan concern **only Server 2016/2019/2022/2025**. A manual 2012 R2 import
uses the separate manual path: powered-off VMware source, operator-selected
storage bus, and optional VirtIO ISO. For first boot, use SATA unless a
VirtIO SCSI boot driver has already been correctly installed and validated
inside that guest. Historical 2012 R2 utilities are not automatic-migration
compatibility promises.

No builds, tests, PowerShell executions, deployments or guest operations performed.

## Deployment and remaining work

- Finish or separately reconcile existing Windows migration attempts **before
  deploying**. Old EXE-only staging manifests are not silently
  upgraded or accepted as new script evidence. Never restage a live owned
  attempt, rewrite its hashes or clear recovery ownership to force continuation.
- The obsolete GuestPrep project, solution/build references and tracked EXE
  are retained pending validation/removal approval. Automatic approval review
  rejected their deletion because validation of the replacement remains pending.
  They are not used by the updated staging/launch code; retaining them does not
  provide a runtime EXE fallback. Original implementation remains a reference.
- Operator: build in Visual Studio and validate on disposable guests for all
  supported releases. Verify SCSI boot, independent MSI checks, static/DHCP and
  IPv6 restrictions, MAC changes, extra disks/mount paths, selected stages,
  task registration/retirement, cleanup, shutdown and QGA/HA completion.
- Include interrupted operations, duplicate/partial installs, stale/malformed
  JSON, changed hashes/nonces/source GUIDs, expired leases, unknown hypervisor,
  task collisions/unknown responses, missing payload/version and denied rights.
- Confirm Windows PowerShell 5.1 Add-Type/argument semantics, JSON output schemas,
  process/progress PID binding and timeout behavior. No functional/boot parity
  is claimed until these operator checks pass. Then remove the obsolete project
  and EXE with explicit approval and update the validation record.

## Validation record

Source review, command/call-site inventory and diff whitespace checks only.
No builds, tests, PowerShell parser/execution, Windows registry/driver/MSI/task
operations, live VM/storage work or deployment by the assistant.

## 2026-11-07 partial preparation report correction

Operator supplied a Prepare report with Success=true but only the scsi stage.
Result and runner replacement now use NullString.Value for a true .NET null
backup path on Windows PowerShell 5.1. Intermediate manifests remain unsuccessful
until the complete requested boot-critical stage sequence is independently
checked by the coordinator. Server checks remain unchanged. The guest exception
was not supplied, so replacement failure is a source diagnosis requiring operator
confirmation, not a demonstrated runtime root cause. No builds/tests executed.
