/*
 * BareProx - Backup and Restore Automation for Proxmox using NetApp
 *
 * Copyright (C) 2025-2026 Tobias Modig
 *
 * This file is part of BareProx.
 *
 * BareProx is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * BareProx is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with BareProx. If not, see <https://www.gnu.org/licenses/>.
 */

(() => {
    'use strict';

    function first(obj) { for (let i = 1; i < arguments.length; i++) { const k = arguments[i]; const v = obj && obj[k]; if (v !== undefined && v !== null) return v; } return undefined; }

    function sourceTemplateFamily(vm) {
        const os = pickOsValueFromGuestString(first(vm, 'guestOs', 'GuestOs', 'guestOsRaw', 'GuestOsRaw') || '');
        const hint = String(first(vm, 'guestOs', 'GuestOs') || '') + ' ' + String(first(vm, 'guestOsRaw', 'GuestOsRaw') || '');
        return nativeLinuxCandidate(vm) || ['l24', 'l26'].includes(os) ||
            /linux|ubuntu|debian|rocky|alma|rhel|centos|fedora|suse|oracle|photon|alpine|gentoo|archlinux/i.test(hint)
            ? 'Linux' : /^(win|w2k|wxp|wvista)/.test(os) || /windows|winxp|w2k|vista/i.test(hint) ? 'Windows' : null;
    }

    function pickOsValueFromGuestString(guestOs) {
        const s = String(guestOs || '').toLowerCase();
        const normalized = s.replace(/[\s_.-]+/g, '');
        // Proxmox does not have a separate Windows Server 2025 OS type.
        // Server 2022 and 2025 use its Windows 11/2022 family (win11).
        if (/(windows server 2025|windows server 2022|server[- ]?2025|server[- ]?2022)/.test(s) ||
            /windows(?:2022|2019)srvnext64guest/.test(normalized) ||
            s.includes('windows11') || s.includes('win11')) return 'win11';
        if (/(windows server 2016|windows server 2019|server[- ]?2016|server[- ]?2019)/.test(s) ||
            /windows(?:9server|9srv|2019srv)64guest/.test(normalized) ||
            s.includes('win10') || s.includes('windows 10')) return 'win10';
        // Windows Server 2012 and 2012 R2 use Proxmox's Windows 8 family.
        // This also covers the ambiguous VMware windows8srv-64 identifier.
        if (/(windows\s+server\s+2012|server[- ]?2012)/.test(s) ||
            /windows8(?:srv|server)64(?:guest)?/.test(normalized) ||
            s.includes('win8') || s.includes('windows 8')) return 'win8';
        if (s.includes('win7') || s.includes('windows 7') || s.includes('2008')) return 'win7';
        if (/(linux|ubuntu|centos|debian|rhel|suse)/.test(s)) return 'l26';
        return 'other';
    }

    const deriveUuid = vm =>
        (vm && (vm.uuid || vm.Uuid || vm.vmUuid || vm.hwUuid || vm.hardwareUuid || vm.biosUuid || vm.vmxUuid || vm.uuidBios)) || '';

    function deriveUefi(vm) {
        const f = String((vm && (vm.firmware || vm.bootFirmware || vm.bios)) || '').toLowerCase();
        return f.includes('efi') || !!(vm && (vm.uefiEnabled || vm.nvram || vm.efi || vm.efidisk));
    }

    function legacyWindowsSataCandidate(vm) {
        return /^windows\s+server\s+2012\s+r2$/i.test(String(first(vm, 'guestOs', 'GuestOs') ?? '').trim());
    }

    function eligibleWindowsServer(vm) {
        if (legacyWindowsSataCandidate(vm)) return true;
        const os = String(first(vm, 'guestOs', 'GuestOs') ?? '').toLowerCase();
        const raw = String(first(vm, 'guestOsRaw', 'GuestOsRaw') ?? '').toLowerCase();
        const norm = raw.replace(/[\s_.-]+/g, '');
        // Explicitly reject older guests, even if VMware's raw ID or a stale
        // scan result suggests a supported operating system.
        if (/\bwindows\s+server\s+(?:2003|2008|2012)(?:\s*r2)?\b/.test(os) ||
            /^(?:windows8srv64|windows8server64|windows8srv64guest|windows8server64guest)$/.test(norm))
            return false;
        // VMware guest IDs identify 64-bit Windows Server versions directly.
        const supportedRaw = [
            'windows9server64guest',     // Windows Server 2016
            'windows9srv64guest',        // Windows Server 2016
            'windows2019srv64guest',     // Windows Server 2019
            'windows2019srvnext64guest', // Windows Server 2022
            'windows2022srvnext64guest'  // Windows Server 2025
        ].includes(norm);
        if (supportedRaw) return true;
        // Only Server 2016/2019/2022/2025 have automatic migration enabled.
        // The scanner's friendly label (e.g. "Windows Server 2025") is
        // therefore sufficient even when GuestOsRaw was not returned.
        return /\bwindows\s+server\s+(?:2016|2019|2022|2025)\b/.test(os);
    }

    function normalizedVmStatus(raw) {
        return String(raw ?? '').trim().toLowerCase().replace(/[\s_-]+/g, '');
    }

    function isGreenStatus(raw, kind) {
        const normalized = normalizedVmStatus(raw);
        return kind === 'power'
            ? ['poweredon', 'on'].includes(normalized)
            : ['running', 'toolsok', 'guesttoolsrunning', 'guesttoolsrunningtrue'].includes(normalized);
    }

    function nativeLinuxCandidate(vm) {
        const family = String(first(vm, 'guestOs', 'GuestOs') ?? '').trim();
        return ['Ubuntu', 'Debian', 'Rocky Linux', 'AlmaLinux', 'CentOS', 'Red Hat Enterprise Linux', 'Linux'].includes(family);
    }

    function nativeEligibleCandidate(vm) {
        return nativeLinuxCandidate(vm) || eligibleWindowsServer(vm);
    }

    function canOfferAutomation(vm) {
        const checked = first(vm, 'snapshotCheckPassed', 'SnapshotCheckPassed') === true;
        const snapshots = first(vm, 'hasVmwareSnapshots', 'HasVmwareSnapshots') === true;
        if (!checked || snapshots) return false;
        return (eligibleWindowsServer(vm) || nativeLinuxCandidate(vm)) &&
            isGreenStatus(first(vm, 'powerStatus', 'PowerStatus'), 'power') &&
            isGreenStatus(first(vm, 'vmwareToolsStatus', 'VmwareToolsStatus'), 'tools');
    }

    function sourceNetworkMacKey(mac) {
        const key = String(mac || '').replace(/[^0-9a-f]/gi, '').toLowerCase();
        return key.length === 12 ? key : '';
    }

    function sourceNetworkMissing(value) {
        const name = String(value || '').trim();
        return !name || name === 'DVS / Not available' || name === 'Not specified in VMX';
    }

    function scanTotalVcpu(vm) {
        const v = first(vm, 'vCpu', 'Vcpu', 'VCPU', 'cpuCores', 'CpuCores', 'cores', 'Cores');
        const n = Number(v);
        return Number.isFinite(n) && n > 0 ? Math.trunc(n) : null;
    }

    function virtioIsoVersion(raw) {
        const match = /virtio[-_]?win[-_]?(\d+(?:[._-]\d+){1,3})(?=\D|$)/i.exec(String(raw || ''));
        return match ? match[1].split(/[._-]/).map(Number) : null;
    }

    function compareVirtioIsoVersions(a, b) {
        for (let i = 0; i < Math.max(a.length, b.length); i++) {
            const diff = (a[i] || 0) - (b[i] || 0);
            if (diff) return diff;
        }
        return 0;
    }

    window.migrationSource = Object.freeze({
        first, sourceTemplateFamily, pickOsValueFromGuestString, deriveUuid, deriveUefi,
        legacyWindowsSataCandidate, normalizedVmStatus, isGreenStatus, nativeLinuxCandidate, nativeEligibleCandidate,
        canOfferAutomation, sourceNetworkMacKey, sourceNetworkMissing, scanTotalVcpu,
        virtioIsoVersion, compareVirtioIsoVersions
    });
})();
