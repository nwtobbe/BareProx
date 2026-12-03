# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),  
and this project ~adheres to [Semantic Versioning](https://semver.org/).


## [2.0.2612.09] - 2026-12-09

### Added
- More granular control over RBAC / Migration

### Changed
- .NET updated

### Fixed
- Removed "discard" on disks during migration.


## [2.0.2612.03] - 2026-12-03

### Added
- SSH key authentication for Proxmox clusters.
- Automatic generation of dedicated SSH keys during setup.
- Support for importing, rotating and revoking SSH keys.
- Optional source IP restrictions for SSH keys.
- The possibility to download logfiles

### Changed
- Import/Include VM page. Looks more organized and easier to use.

### Fixed
- Fixed color themes for some UI elements
- Some minor error messages in the logs

## [2.0.2611.29] - 2026-10-29

### Note from the author: 
Version 2 is a major release with many new features and changes. 
I’ve listed the main ones below, and I may have missed a few.
I haven’t been able to test everything even if I've spent hours/days/weeks on testing, so please report any issues you find. 
I’ll do my best to fix them as soon as I can. 
Please note that this application is developed during my spare time.

### Added
- BareProx main
  - New GUI with dark and light themes
  - New Setup wizard for first time users
  - Role-based access control
  - Account Security settings
  - Two-factor authentication support
  - Audit logging
  - Support for the Proxmox datacenter API token policy (expiry, max lifetime, privilege separation)
- Backup / Restore
  - Support for Backup / Restore of VMs migrated with "keep existing VMDKs" (flexvols)
  - Support for Restore of VMs migrated with "keep existing VMDKs" to RAW (flexvols)
  - Proxmox VE 9.3: guest identity (UID) is preserved on restore. Replacing a VM keeps its UID, and superseded original disks are removed after a successful replacement restore
- Migration
  - Proxmox tags for migrated VMs (follows the destination cluster's tag policy)
  - Support for converting VMDK:s to QCOW2 and RAW during migration
  - Templates
  - Reports with scheduled email delivery or on demand
  - Basic revert for failed migrations
  - Support for multiple migration datastores
  - A vm can now be removed from queue when migrated or failed with the option to delete the safety snapshot for that vm
  - Download and upload of offline migration packages for Red Hat Enterprise Linux 8 - 10
  - Proxmox VE 9.3: migrated VMs get a native guest identity (UID), and the VMID range and "Unique"/"Enforce" settings for Next Free Guest ID are honored
  - Supported Operating Systems for automated migration:
	- Windows Server 2012 R2
	- Windows Server 2016
	- Windows Server 2019
	- Windows Server 2022
	- Windows Server 2025
	- Ubuntu 22 - 26
	- Debian 12 - 13
	- Alma Linux 9 - 10
	- CentOS Stream 9 - 10
	- Rocky Linux 8 - 10
	- Red Hat Enterprise Linux 8 - 10

### Changed
- Restore now uses file cloning on FlexVol-backed datastores
- Improved migration queue handling
- Improved Proxmox monitoring
- Improved email alerts
- Improved logging and error handling
- Improved handling of dummy devices during manual migration
  - If the vm has two or more disks Bareprox does not need to create a dummy disk to be able to migrate the vm. It will now use the second disk as the "dummy" disk.
- Better verification during restore.
- Restore to a new VM now lets you choose the VMID
- The help content is even worse than before, but at least something exists.

### Fixed
- Security updates.
- Log rotation not working correctly
- And a lot, lot more.

### Important note:
- TPM devices are an issue when using snapshot as volume chain. BareProx will not take snapshots of those vm:s until Proxmox has fixed the issue.
  - Please do not use TPM devices
- VM:s residing on multiple datastores are not supported. Not for migration nor backup/restore. Please move the vm:s to a single datastore before using BareProx.
- Proxmox VE 9.3 with "Unique" and "Enforce" enabled: a VMID that a failed migration or restore has already used cannot be reused. Request a new VMID before retrying.

## [1.0.2610.21] - 2026-10-21

### Added
- 

### Changed
- 

### Fixed
- Git messing up the drivers for virtio

## [1.0.2610.18] - 2026-10-18

### Added
- virtio 0.1.302 windows
- Automated migration for Windows Server 2016, 2019, 2022, and 2025 guests.
- Overview of migration queue and status of each queued VM.
- Reporting of migration results via email, including success/failure and any errors encountered.

### Changed
- Homescreen now displays datastores

### Fixed
- Security updates


## [1.0.2610.09] - 2026-10-09

### Added
- Check for dublicate disk ID:s during migration

### Changed
- Updated .NET
- Removed Firewall for nics.
- Migration now sets the latest q35 type

### Fixed
- Improved the check for disabled NetApp volumes.


## [1.0.2604.17] - 2026-04-17

### Added
- Network migration tool on the help page for migration

### Changed
- Updated to .NET 10

### Fixed
- Replication not visible, reverted back to mainDB for repl relatinships.
- Small fix for applying export policy during restore.


## [1.0.2601.28] - 2026-01-28

## Added
- Settings / System / Advanced. The possibility to mess things up by tweaking the parallellism of snapshots creation and deletion.

### Changed
- Minor tweaks for Proxmox Authentication.
- Minor tweaks in Inventory / VM-disks
- Program version is now shorter.
- Changed timeout value for Proxmox snapshots.
- Changed error handling for proxmox snapshots.
- Changed backup job error handling.

### Fixed
- Settings / Migration. Defaults to 2 vcpus if we cannot read the original vm cpu count.
- Settings / Migration. Can now handle missmatch in volume names. Yes, you can now name datastores in proxmox so it differs from the actual volume name i NetApp. I do not understand why you want that. But it's possible.
- Settings / Migration. Updated Mappings for scsi-controllers. Note. Proxmox can boot a vm with the controller VMware PVSCSI if the vm is configured with VMware Paravirtual in the vmx-file. (Windows)



## [1.0.2511.1920] - 2025-11-19

### Fixed
- Settings / Proxmox / Storage now displays the remote mount path.
- Settings / Migration. Next available {vmid} is now suggested when preparing for migration.
- Settings / Migration. Handling "strange naming" of Virtual Machines is introduced and inforced.



## [1.0.2511.1720] - 2025-11-17

### Changed
- Settings / Migration / Settings. Added status if configured or not.

### Fixed
- Added code to handle people not able to keep the naming correct for Proxmox volumes / NetApp volumes and Junction Paths.
- Filter on iso:s on backup



## [1.0.2511.1718] - 2025-11-17

### Changed
- Job concurrency decreased to 2 from 4 to lower the load on the sqlite db. If someone notices db issues please report and we lower it to 1.
- Page Jobs. Limit the number of rows to display at a time.
- Migration. Changed from VirtIO Block Device to the correct SCSI Device when using prepare for VirtIO!

### Fixed
- Restore Now not handling Locking



## [1.0.2511.1415] - 2025-11-14

## Added
- Mount vm disks from snapshots to another vm under Netapp / Snapshots. It is available from backups created from this version and forward.

### Changed
- Small change to the restoreflow to better handle missmatch in volume names
- Netapp / Snapshots
- Selected NetApp volumes now displays the number of selected volumes.



## [1.0.2511.1213] - 2025-11-12

## Added
- BareProx_qeryDB, extra DB
- API Tokens, default for new clusters, enabled in settings for existing cluster

### Changed
- When adding a Proxmox cluster now we can use the API instead of SSH for discovery
- Help! Started writing the booring help-text
- Updated restore functionality to better handle errors and volume lookups



## [1.0.2511.0713] - 2025-11-07

## Added
- Possibility to add certificates in the form of .pfx (PKCS#12)

### Changed
- Page Settings/System. New layout
- Page Settings/Proxmox New add cluster method



## [1.0.2511.0519] - 2025-11-05

### Changed
- Added ca-certificates to docker image



## [1.0.2511.0518] - 2025-11-05

### Changed
- Code cleanup



## [1.0.2511.0513] - 2025-11-05

### Added
- Email Notifications / Backup Schedule instead of global. Notifications gets disabled when applying this update.

### Changed
- Page Settings NetApp. Small help text for volumes
- Page Settings Proxmox. Only one cluster is now allowed.
- Page Backup Create/Edit. Added Notifications
- Improvements on background services

### Fixed
- Update check
- Validation for storageselection.



## [1.0.2511.0413] - 2025-11-04

### Added
- Check for in use selected storage on netapp controllers

### Changed
- Page NetApp Settings. Selection of volumes
- Page Home. Host info

### Fixed
- Changes in db for NetApp Selected volumes


## [1.0.2511.0413] - 2025-11-04

### Fixed
- Migration not honoring the selected host
- Multiple netapp controllers causing confusion.



## [1.0.2510.3113] - 2025-10-31

### Fixed
- Page Settings Netapp. Selected volumes not getting display as selected.



## [1.0.2510.3113] - 2025-10-31

### Added
- Basic email notification
- Update notifications

### Changed
- Page. Settings/System
- Page. Cleanup. Now only one click at a time.
- Page. Proxmox. Added search and expand

### Fixed
- Page. Jobs. Truncated error messages



## [1.0.2510.2015] - 2025-10-25

### Changed
- About Page
- Job Page
- Logging
- Netapp volume clone delete now skipping recovery queue

### Fixed
- Security updates
- Performance improvements
- DB improvements
- Snaplock not reading the compliance clock for reference


## [1.0.2510.2014] - 2025-10-20

### Changed
- Security updates

### Fixed
- Snapshots not getting the correct labels Manual/hourly/daily/weekly



## [1.0.2510.2013] - 2025-10-20

### Added
- Support for Snapshots as volume chains
- A bonus feature
- compression of old logfiles (keeps ~30 days)
- Restore:
	Generate new uuid + vmgenid
	Generate new mac addresses for nics
	Rollback snapshot
	VmState Warning for Rollback
- Probably new bugs.
- Account verification for Netapp Clusters on add/edit

### Changed
- Settings / Proxmox
- Settings / Netapp
- Backup / Create Schedules
- Backup / Edit Schedules

### Fixed

- Job cleanup after 30 days (failed/cancelled/stuck)
- Snapshots not getting the correct labels Manual/hourly/daily/weekly
- VMID duplication issue when creating new VMs
- Excluded VMs in jobs are now gettings excluded from proxmox options
- Security updates, including CVE-2025-55315
- Performance improvements



## [1.0.2510.0914] - 2025-10-09

### Fixed

- paused VM not resumed by BareProx, Fixed by lchanouha (Sorry for the late merge)

## [1.0.2509.2513] – 2025-09-25

### Fixed

- Changed the way how Snapmirror relationships are updated. 
- Fixed cleanup when removing netapp-cluster
- Update of variuos modules.



## [1.0.2509.0420] - 2025-09-04

### Fixed

- Restore of EFI boot disks.
- Minor menu issue



## [1.0.2506.1614] - 2025-06-16

### Added

- More help text

### Fixed

- Restore view now grouping vm:s and a new dialogue appears to select restore point when clicking on a vm.
- User management. Now we can create lock and delete users again.
- Restore vm as create new vm. Changed move vm-disks to new vmid to instead create symlink to new id. Just to mitigate low space issues.
  And it's faster.
- Mount from Secondary is now working
- Restore from Secondary is now working.



## [1.0.2506.1708] - 2025-06-17

### Added

- Cleanup, added unmount from all hosts and delete mountpoint. Proxmox Api only removes the mountpoint in gui, not from the hosts.
- SSH for some functions since the Proxmox API is quite restrictive.

### Fixed

- Restore, changed from api to ssh for configuration files due to the fact that proxmox api does not handle restoring vm:s with snapshots
- Backup, changed reading vm:s configurations from api to ssh due to that we don't get all properties when reading from api.
- Restore, changed when restoring a vm with disabled nics. The nics, now, actually gets disabled instead of removed.
- Backup/Restore, new db-entries for config. Old restores may not work without manual configuration.