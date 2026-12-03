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
    const byId = id => document.getElementById(id);
    const form = byId('bulk-template-form');
    if (!form) return;
    const editor = new AbortController();
    // Match NativeVcenterGuestProcessHttp.MaximumInFlight. Reserve headroom
    // for Guest Prep and shutdown while the migration runner is active.
    const BULK_CREDENTIAL_CHECKS = 4;
    const BULK_CHECKS_WHILE_RUNNING = 2;
    const activeChecks = new Set();
    const manualChecks = new Map();
    let pumpScheduled = false;
    let queueStateKnown = false;
    const PROOF_QUEUE_MARGIN_MS = 60 * 1000;
    let preparingQueue = false;
    let userActivityGeneration = 0;

    const {
        first, sourceTemplateFamily, pickOsValueFromGuestString, deriveUuid, deriveUefi,
        legacyWindowsSataCandidate, canOfferAutomation: sourceCanOfferAutomation, normalizedVmStatus, sourceNetworkMacKey, sourceNetworkMissing,
        scanTotalVcpu, virtioIsoVersion, compareVirtioIsoVersions
    } = window.migrationSource;
    const automationAvailability = JSON.parse(byId('bulk-automation-availability').textContent);
    function canOfferAutomation(vm) {
        return automationAvailability.vcenterConfigured && sourceCanOfferAutomation(vm);
    }
    const targets = JSON.parse(byId('bulk-template-target').textContent);
    const targetById = new Map(targets.map(target => [Number(target.id), target]));
    const capabilitiesById = new Map();
    const tagPoliciesByClusterId = new Map();
    const tagPolicyQueue = [];
    let activeTagPolicyRequests = 0;
    const datastoreForm = byId('bulk-datastore-form');
    const datastorePicker = byId('bulk-datastore-select');
    const datastoreRefresh = byId('bulk-datastore-refresh');
    const token = form.querySelector('[name="__RequestVerificationToken"]').value;
    const sourceBody = byId('bulk-source-vms'), inventoryStatus = byId('bulk-inventory-status');
    const capabilityStatus = byId('bulk-capability-status'), queueStatus = byId('bulk-queue-status');
    const search = byId('bulk-search'), selectVisible = byId('bulk-select-visible');
    const guestOsFilter = byId('bulk-guest-os'), guestOsSort = byId('bulk-sort-guest-os');
    const sourceSummary = byId('bulk-source-selection'), sourceEmpty = byId('bulk-source-empty');
    const guestOsCollator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
    let guestOsSortDirection = 0;
    const emptySelection = byId('bulk-selected-empty'), status = byId('bulk-template-status');
    const addButton = byId('bulk-add');
    const families = ['Windows', 'Linux'];
    const pickers = Object.fromEntries(families.map(family => [
        family, byId('bulk-' + family.toLowerCase() + '-template')
    ]));
    const familyCards = Object.fromEntries(families.map(family => [
        family, byId('bulk-' + family.toLowerCase() + '-vms')
    ]));
    const templates = {};
    const templateLoads = {};
    const rows = [];
    const macPattern = /^([0-9a-f]{2}:){5}[0-9a-f]{2}$/i;
    const unicastMacPattern = /^[0-9a-f][02468ace](?::[0-9a-f]{2}){5}$/i;
    const diskModes = { 0: 'Use existing VMDKs (fast)', 2: 'Convert to QCOW2', 3: 'Convert to RAW' };
    const diskLimits = { ide: 3, sata: 5, virtio: 15, scsi: 30 };
    const destination = row => capabilitiesById.get(Number(row.target.id)) || {};
    const targetLabel = target => [target.storageIdentifier, target.clusterName, target.hostName].filter(Boolean).join(' · ');
    let latestOwnership, queueRefreshRunning = false, submissionVersion = 0, submitting = false;

    function element(tag, className, value) {
        const el = document.createElement(tag);
        if (className) el.className = className;
        if (value != null) el.textContent = value;
        return el;
    }

    // Never infer a destination network from a VLAN or a similar-looking label.
    // Select only a unique exact name match; leave manual selections untouched.
    function matchSourceBridge(row, nic) {
        const bridges = destination(row).bridges || [];
        if (nic.bridgeTouched || nic.bridge || sourceNetworkMissing(nic.source)) return;
        const normalized = value => String(value || '').trim().replace(/\s+/g, ' ').toLowerCase();
        const sourceName = normalized(nic.source);
        if (!sourceName) return;
        const matches = bridges.filter(bridge => normalized(bridge) === sourceName);
        if (matches.length !== 1) return;
        nic.bridge = matches[0];
        if (nic.bridgeSelect) nic.bridgeSelect.value = nic.bridge;
    }

    async function request(endpoint, { query, body, timeout = 40000, signal = editor.signal } = {}) {
        const url = new URL(endpoint, location.href);
        for (const [key, value] of Object.entries(query || {})) url.searchParams.set(key, value);
        const headers = { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' };
        if (body != null) Object.assign(headers, {
            'Content-Type': 'application/json', RequestVerificationToken: token
        });
        const deadline = AbortSignal.timeout(timeout);
        const requestSignal = signal ? AbortSignal.any([signal, deadline]) : deadline;
        const response = await fetch(url, {
            credentials: 'same-origin', cache: 'no-store', redirect: 'error', headers,
            signal: requestSignal,
            ...(body != null ? { method: 'POST', body: typeof body === 'string' ? body : JSON.stringify(body) } : {})
        });
        const data = await response.json().catch(() => null);
        requestSignal.throwIfAborted();
        if (!response.ok || !data || data.ok === false) {
            const error = new Error(data?.error || data?.message || 'Request failed (HTTP ' + response.status + ').');
            error.rejected = (!response.ok && response.status < 500) || data?.ok === false;
            throw error;
        }
        return data;
    }

    async function loadChoices(family) {
        const picker = pickers[family];
        const feedback = byId('bulk-' + family.toLowerCase() + '-template-status');
        setActivityStatus(feedback, 'Loading templates…', true, true);
        try {
            const choices = [];
            for (let page = 1; page <= 10000; page++) {
                const data = await request(form.dataset.templateChoicesUrl, { query: { guestFamily: family, page } });
                choices.push(...data.templates);
                if (!data.hasMore) break;
            }
            choices.sort((a, b) => a.name.localeCompare(b.name));
            picker.replaceChildren(new Option(choices.length ? 'Choose a template' : 'No templates available', ''));
            for (const choice of choices)
                picker.add(new Option(choice.name + ' · ' + choice.migrationMode, choice.id + ':' + choice.version));
            picker.disabled = !choices.length;
            setActivityStatus(feedback, '');
        } catch (error) {
            if (editor.signal.aborted) return;
            picker.replaceChildren(new Option('Templates unavailable', ''));
            setActivityStatus(feedback, error.message);
        }
    }

    function powerStatusLabel(vm) {
        const status = normalizedVmStatus(first(vm, 'powerStatus', 'PowerStatus'));
        if (status === 'poweredon' || status === 'on') return 'Powered on';
        if (status === 'poweredoff' || status === 'off') return 'Powered off';
        return status === 'suspended' ? 'Suspended' : 'Power state unverified';
    }

    function powerStatusDot(vm) {
        const label = powerStatusLabel(vm);
        const dot = element('span', 'bulk-power-dot' +
            (label === 'Powered on' ? ' is-on' : label === 'Powered off' ? ' is-off' : ''));
        dot.setAttribute('role', 'img');
        dot.setAttribute('aria-label', label);
        dot.title = label;
        return dot;
    }

    function sourceHeading(row, nameTag, nameClass) {
        const heading = element('div');
        const title = element('div', 'd-flex align-items-center gap-2');
        const name = element(nameTag, nameClass, row.name);
        title.append(name);
        const button = element('button', 'btn btn-sm btn-outline-secondary border-0 p-1 lh-1 fs-5 flex-shrink-0');
        button.type = 'button';
        button.title = 'Refresh VMware power, Tools and networks';
        button.setAttribute('aria-label', button.title + ' for ' + row.name);
        const icon = element('span', '', '↻');
        icon.setAttribute('aria-hidden', 'true');
        button.append(icon);
        button.addEventListener('click', () => void refreshSourceStatus(row));
        title.append(button);
        const feedback = element('p', 'small text-muted mb-0');
        feedback.setAttribute('role', 'status');
        heading.append(title, feedback);
        return { heading, name, button, feedback };
    }

    function displaySourceStatus(row) {
        const disabled = row.refreshingSource || row.queuedHere || row.submitted || !row.name || row.uuidKey.length !== 32;
        for (const view of [row.sourceHeading, row.cardHeading]) {
            if (!view) continue;
            view.button.disabled = !!disabled;
            view.feedback.textContent = row.sourceRefreshMessage || '';
            view.feedback.classList.toggle('text-danger', row.sourceRefreshFailed === true);
            view.feedback.classList.toggle('text-muted', row.sourceRefreshFailed !== true);
        }
    }

    const uuidKeyFor = uuid => (uuid || '').replace(/[^a-f0-9]/gi, '').toLowerCase();
    const sourceKeys = sources => ({
        paths: new Set(sources.map(item => item.vmxPath).filter(Boolean)),
        uuids: new Set(sources.map(item => uuidKeyFor(item.uuid)).filter(Boolean))
    });
    const matchesSource = (keys, vmxPath, uuidKey) => keys.paths.has(vmxPath) || keys.uuids.has(uuidKey);

    // Keep selection eligibility unchanged; update the discreet indicator
    // and its reason whenever queue ownership changes.
    function displaySelectionAvailability(row) {
        const reason = row.queuedHere ? 'Already in migration queue' :
            row.submitted ? 'Queue submission pending' : row.baseBlockReason;
        const unavailable = row.check.disabled;
        const tooltip = unavailable ? 'Cannot select: ' + reason : '';
        row.check.hidden = unavailable;
        row.selectionIcon.hidden = !unavailable;
        row.sourceHeading.name.classList.toggle('bulk-source-name-unavailable', unavailable);
        row.sourceHeading.name.title = tooltip;
        row.selectionIcon.title = tooltip;
        row.selectionIcon.setAttribute('aria-label', 'Cannot select ' + row.name + ': ' + reason);
        row.sourceStatus.textContent = row.queuedHere ? 'In queue' :
            row.submitted ? 'In queue job' : row.baseBlockReason || 'Available';
    }

    function addSource(vm, target) {
        const nicList = (first(vm, 'nics', 'Nics') || []).map(nic => {
            const sourceMac = String(first(nic, 'mac', 'Mac') || '').trim();
            return {
                sourceMac, destinationMac: sourceMac,
                source: first(nic, 'sourceNetwork', 'SourceNetwork') || '',
                bridge: '', vlan: ''
            };
        });
        const vmxPath = first(vm, 'vmxPath', 'VmxPath');
        const uuid = deriveUuid(vm);
        const uuidKey = uuidKeyFor(uuid);
        const family = sourceTemplateFamily(vm), name = first(vm, 'name', 'Name') || '';
        const guestOs = String(first(vm, 'guestOs', 'GuestOs') || '').trim() || 'Unknown';
        const hasSnapshots = first(vm, 'hasVmwareSnapshots', 'HasVmwareSnapshots') === true;
        const baseBlockReason = hasSnapshots ? 'VMware snapshots present' :
            first(vm, 'snapshotCheckPassed', 'SnapshotCheckPassed') !== true ? 'Snapshot check unavailable' :
            !vmxPath || uuidKey.length !== 32 ? 'Missing source identity' :
            !family ? 'Guest OS family unknown' : '';
        const tr = element('tr');
        const check = element('input', 'form-check-input');
        check.type = 'checkbox';
        check.setAttribute('aria-label', 'Select ' + name);
        check.disabled = !!baseBlockReason;
        const cell = element('td');
        const selectionIcon = element('span', 'bulk-selection-unavailable-icon');
        selectionIcon.hidden = true;
        selectionIcon.setAttribute('role', 'img');
        cell.append(check, selectionIcon);
        const sourceStatus = element('td', 'small');
        sourceStatus.id = 'bulk-source-status-' + rows.length;
        check.setAttribute('aria-describedby', sourceStatus.id);
        const powerCell = element('td');
        powerCell.append(powerStatusDot(vm));
        const row = { vm, target, name, family, guestOs, uuid, uuidKey, vmxPath, nics: nicList, tr, check, selectionIcon, sourceStatus, powerCell,
            queuedHere: false, submitted: false, baseBlockReason, filter: (name + ' ' + guestOs + ' ' + targetLabel(target)).toLowerCase() };
        row.sourceHeading = sourceHeading(row, 'span', 'text-break fw-semibold');
        const nameCell = element('td');
        nameCell.append(row.sourceHeading.heading);
        const datastoreCell = element('td');
        datastoreCell.append(element('div', 'fw-medium', target.storageIdentifier),
            element('div', 'small text-muted', [target.clusterName, target.hostName].filter(Boolean).join(' · ')));
        tr.append(cell, nameCell, datastoreCell, element('td', '', guestOs), powerCell, element('td', 'text-end', nicList.length), sourceStatus);
        sourceBody.append(tr);
        rows.push(row);
        displaySelectionAvailability(row);
        displaySourceStatus(row);
        check.addEventListener('change', renderSelection);
    }

    const selectedRows = () => rows.filter(row => row.check.checked && !row.check.disabled);
    const selectedPending = selectedRows;
    const profileFor = row => templates[row.family];
    const automatic = row => profileFor(row)?.migrationMode === 'Automatic';
    const macModeFor = (row, nic) => nic.macMode ?? profileFor(row)?.options?.DefaultNicMacMode ?? 'Keep';
    function destinationMacFor(row, nic) {
        const mode = macModeFor(row, nic);
        return mode === 'Auto' ? null : mode === 'Keep' ? nic.sourceMac : nic.destinationMac;
    }
    const currentProof = (row, margin = 0) => !!row.proof && !row.renewingProof &&
        row.proof.template === profileFor(row) && row.proof.expiresAt > Date.now() + margin;

    function renewableProof(row) {
        const plan = profileFor(row);
        return automatic(row) && row.proof?.template === plan && row.proof.savedCredentials === true &&
            row.credentialState === 'ok' && !row.verifying && !manualChecks.has(row) &&
            !row.overrideOpen && !row.credentialDetails?.open &&
            String(row.username ?? plan.guestUsername ?? '').trim() === String(plan.guestUsername ?? '').trim() &&
            !row.password?.value && !profileError(row);
    }

    function idleRenewalAllowed(row) {
        return document.visibilityState === 'visible' &&
            row.backgroundRenewedAtActivity !== userActivityGeneration;
    }

    // Pending renewals carry an explicit reason until the pool dispatches them.
    // The ordinary first-verification path never dispatches an expired proof.
    function canDispatchProofRenewal(row) {
        if (!row.renewingProof || !renewableProof(row)) return false;
        if (row.pendingProofRenewal === 'queue') return preparingQueue;
        return row.pendingProofRenewal === 'background' && idleRenewalAllowed(row);
    }

    function markProofRenewal(row, margin = 0, forQueue = false) {
        if (forQueue && row.renewingProof) {
            if (row.pendingProofRenewal === 'background')
                row.pendingProofRenewal = 'queue';
            return false;
        }
        if (!forQueue && !idleRenewalAllowed(row)) return false;
        if (row.renewingProof || !renewableProof(row) ||
            row.proof.expiresAt > Date.now() + margin) return false;
        row.renewingProof = true;
        row.pendingProofRenewal = forQueue ? 'queue' : 'background';
        return true;
    }

    function cancelPendingProofRenewal(row) {
        if (!row.pendingProofRenewal || row.verifying) return;
        // Keep the existing proof and attempted template. Only the explicit
        // renewal path may recheck it; expiration alone is not a first check.
        row.pendingProofRenewal = null;
        row.renewingProof = false;
    }

    function populateBridgeOptions(row, nic) {
        const { capabilities, bridges = [], failed } = destination(row);
        const bridge = nic.bridgeSelect;
        const placeholder = !capabilities ? failed ? 'Destination networks unavailable' : 'Loading destination networks…'
            : bridges.length ? 'Select bridge' : 'No bridges available';
        bridge.replaceChildren(new Option(placeholder, ''));
        for (const name of bridges) bridge.add(new Option(name, name));
        matchSourceBridge(row, nic);
        bridge.value = nic.bridge;
        bridge.disabled = !bridges.length;
    }

    function addNicTable(card, row) {
        if (!row.nics.length) {
            card.append(element('p', 'text-muted small mb-0', 'No source NICs detected.'));
            return;
        }
        const wrapper = element('div', 'table-responsive');
        const table = element('table', 'table table-sm align-middle mb-0');
        const header = table.createTHead().insertRow();
        for (const title of ['NIC / VMware MAC', 'Proxmox MAC', 'VMware network', 'Proxmox bridge', 'VLAN']) {
            const th = element('th', '', title);
            th.scope = 'col';
            header.append(th);
        }
        const body = table.createTBody();
        row.nics.forEach((nic, index) => {
            const tr = body.insertRow();
            const sourceMacCell = tr.insertCell();
            sourceMacCell.className = 'text-nowrap';
            sourceMacCell.textContent = (index + 1) + ' · ' + (nic.sourceMac || 'MAC unavailable');
            const macPicker = element('div', 'migration-mac-picker');
            const mode = element('select', 'form-select form-select-sm');
            mode.add(new Option('Keep', 'Keep'));
            mode.add(new Option('Change', 'Manual'));
            mode.add(new Option('Random', 'Auto'));
            mode.value = macModeFor(row, nic);
            mode.setAttribute('aria-label', row.name + ' NIC ' + (index + 1) + ' Proxmox MAC mode');
            const mac = element('input', 'form-control form-control-sm');
            Object.assign(mac, { type: 'text', value: nic.destinationMac, spellcheck: false, autocomplete: 'off' });
            mac.setAttribute('aria-label', row.name + ' NIC ' + (index + 1) + ' Proxmox MAC');
            function showMac() {
                mac.classList.toggle('d-none', mode.value !== 'Manual');
            }
            showMac();
            mode.addEventListener('change', () => { nic.macMode = mode.value; showMac(); updateState(); });
            mac.addEventListener('input', () => { nic.destinationMac = mac.value.trim(); updateState(); });
            macPicker.append(mode, mac);
            tr.insertCell().append(macPicker);
            nic.sourceCell = tr.insertCell();
            nic.sourceCell.textContent = nic.source || 'Network unavailable';
            const bridge = element('select', 'form-select form-select-sm');
            bridge.setAttribute('aria-label', row.name + ' NIC ' + (index + 1) + ' Proxmox bridge');
            nic.bridgeSelect = bridge;
            populateBridgeOptions(row, nic);
            bridge.addEventListener('change', () => {
                nic.bridgeTouched = true;
                nic.bridge = bridge.value;
                updateState();
            });
            tr.insertCell().append(bridge);
            const vlan = element('input', 'form-control form-control-sm');
            Object.assign(vlan, { type: 'number', min: '1', max: '4094', step: '1', placeholder: 'Untagged', value: nic.vlan,
                disabled: row.queuedHere === true });
            vlan.setAttribute('aria-label', row.name + ' NIC ' + (index + 1) + ' VLAN');
            vlan.addEventListener('input', () => { nic.vlan = vlan.value; nic.invalidVlan = !vlan.validity.valid; updateState(); });
            tr.insertCell().append(vlan);
        });
        wrapper.append(table);
        card.append(wrapper);
        row.networkFeedback = null;
        if (row.nics.some(nic => sourceNetworkMissing(nic.source))) {
            const feedback = element('div', 'form-text');
            feedback.setAttribute('role', 'status');
            row.networkFeedback = feedback;
            card.append(feedback);
            showNetworkLookupState(row);
        }
    }

    function showNetworkLookupState(row) {
        if (!row.networkFeedback) return;
        const unresolved = row.nics.some(nic => sourceNetworkMissing(nic.source));
        row.networkFeedback.textContent = unresolved
            ? row.networkPending ? 'Looking up VMware distributed port groups through vCenter…'
                : row.networkLookupError || 'Some VMware network names are unavailable. Identify each adapter by MAC.'
            : 'VMware network names resolved through vCenter.';
    }

    function invalidateVerification(row) {
        manualChecks.delete(row);
        row.verificationRequest?.abort();
        row.verificationRequest = null;
        row.verifying = false;
        row.proof = null;
        row.renewingProof = false;
        row.pendingProofRenewal = null;
        row.credentialState = 'idle';
        row.credentialError = '';
    }

    // Advisory only. Each selected destination has its own policy; the
    // authoritative permission check still runs at queue admission and write.
    const templateTags = row => String(profileFor(row)?.options?.ProxmoxTags ?? '').trim();

    function loadSelectedTagPolicies() {
        for (const row of selectedPending()) {
            const id = Number(row.target.clusterId);
            if (!templateTags(row) || tagPoliciesByClusterId.has(id)) continue;
            tagPoliciesByClusterId.set(id, { loading: true });
            tagPolicyQueue.push(id);
        }
        while (!editor.signal.aborted && activeTagPolicyRequests < 3 && tagPolicyQueue.length) {
            const id = tagPolicyQueue.shift();
            activeTagPolicyRequests++;
            void request(form.dataset.vmTagsUrl, { query: { clusterId: id }, timeout: 15000 })
                .then(policy => {
                    if (!Array.isArray(policy.tags) || !Array.isArray(policy.registeredTags) ||
                        typeof policy.canCreate !== 'boolean' || typeof policy.caseSensitive !== 'boolean')
                        throw new Error('Invalid tag policy.');
                    tagPoliciesByClusterId.set(id, { policy });
                })
                .catch(() => tagPoliciesByClusterId.set(id, { failed: true }))
                .finally(() => {
                    activeTagPolicyRequests--;
                    if (!editor.signal.aborted) updateState();
                });
        }
    }

    function updateTagNotice(row) {
        if (!row.tagNotice?.isConnected) return;
        const tags = templateTags(row);
        const state = tagPoliciesByClusterId.get(Number(row.target.clusterId));
        let message = '', warning = false;
        if (tags) {
            if (state?.failed) {
                warning = true;
                message = 'Tag policy unavailable. Migration can continue; tags will be checked again.';
            } else if (state?.policy) {
                const p = state.policy;
                const canonical = tag => p.caseSensitive ? tag : tag.toLowerCase();
                const allowed = new Set(p.tags.map(canonical));
                const registered = new Set(p.registeredTags.map(canonical));
                const denied = tags.split(';').map(tag => tag.trim()).filter(tag =>
                    p.mode === 'none' || registered.has(canonical(tag)) ||
                    ((p.mode !== 'free' || !p.canCreate) && !allowed.has(canonical(tag))));
                if (denied.length) {
                    warning = true;
                    message = 'Tags not allowed by destination: ' + denied.join(', ') +
                        '. Migration can continue; tag assignment may be skipped.';
                }
            }
        }
        row.tagNotice.textContent = message;
        row.tagNotice.className = 'small mb-2 ' + (warning ? 'text-warning' : 'text-muted');
        row.tagNotice.hidden = !message;
        row.tagRetry.hidden = !tags || !state?.failed;
    }

    function renderSelection() {
        const selected = selectedRows();
        emptySelection.hidden = !!selected.length;
        for (const family of families) {
            byId('bulk-' + family.toLowerCase() + '-choice').hidden = !selected.some(row => row.family === family);
            familyCards[family].replaceChildren();
        }
        for (const row of rows) {
            if (selected.includes(row)) continue;
            manualChecks.delete(row);
            cancelPendingProofRenewal(row);
            if (row.verificationRequest) {
                invalidateVerification(row);
                row.credentialAttemptedFor = null;
            }
            if (row.password) row.password.value = '';
        }
        for (const row of selected) {
            const plan = profileFor(row);
            const cards = familyCards[row.family];
            if (row.card && row.renderedPlan === plan && row.renderedVmid === row.queuedHere) {
                cards.append(row.card);
                continue;
            }
            const card = element('section', 'bulk-vm-card border rounded p-3 mb-3');
            row.card = card; row.renderedPlan = plan; row.renderedVmid = row.queuedHere;
            const heading = element('div', 'bulk-vm-card-heading d-flex align-items-start justify-content-between gap-2 mb-3');
            row.cardHeading = sourceHeading(row, 'h5', 'h4 mb-0 text-break');
            heading.append(row.cardHeading.heading);
            displaySourceStatus(row);
            if (!row.queuedHere) {
                const remove = element('button', 'btn-close flex-shrink-0');
                remove.type = 'button';
                remove.setAttribute('aria-label', 'Remove ' + row.name + ' from selection');
                remove.title = 'Remove from selection';
                remove.addEventListener('click', () => {
                    row.check.checked = false;
                    renderSelection();
                });
                heading.append(remove);
            }
            card.append(heading, element('p', 'small text-muted', targetLabel(row.target)));
            const disks = first(row.vm, 'disks', 'Disks') || [];
            const bootPath = String(first(disks[0], 'source', 'Source') || '');
            const bootDisk = bootPath.split(/[\\/]/).pop();
            const mode = diskModes[plan?.options?.DiskMode ?? 0];
            card.append(element('p', 'small text-muted mb-2',
                plan ? [plan.name, plan.migrationMode, mode, bootDisk ? 'Boot disk: ' + bootDisk : 'No disks detected'].join(' · ') :
                    'Choose a ' + row.family + ' template.'));
            row.feedback = element('p', 'small mb-2');
            row.feedback.setAttribute('role', 'status');
            card.append(row.feedback);
            row.tagNotice = element('p', 'small mb-2 text-muted');
            row.tagNotice.setAttribute('role', 'status');
            row.tagNotice.hidden = true;
            row.tagRetry = element('button', 'btn btn-sm btn-outline-secondary mb-2', 'Retry tag policy');
            row.tagRetry.type = 'button';
            row.tagRetry.hidden = true;
            row.tagRetry.addEventListener('click', () => {
                tagPoliciesByClusterId.delete(Number(row.target.clusterId));
                updateState();
            });
            card.append(row.tagNotice, row.tagRetry);
            if (automatic(row) && !row.queuedHere && canOfferAutomation(row.vm)) {
                const override = element('details', 'small mb-3');
                override.open = row.overrideOpen === true;
                override.addEventListener('toggle', () => {
                    row.overrideOpen = override.open;
                    updateState();
                });
                override.append(element('summary', '', 'Use different credentials for this VM'));
                const fields = element('div', 'bulk-credential-fields mt-2');
                const user = element('input', 'form-control form-control-sm');
                Object.assign(user, { type: 'text', autocomplete: 'off', placeholder: 'Guest username',
                    value: row.username ?? plan.guestUsername ?? '' });
                user.setAttribute('aria-label', row.name + ' guest username');
                user.addEventListener('input', () => {
                    row.username = user.value;
                    invalidateVerification(row);
                    updateState();
                });
                const password = element('input', 'form-control form-control-sm');
                Object.assign(password, { type: 'password', autocomplete: 'new-password', placeholder: 'Guest password' });
                password.setAttribute('aria-label', row.name + ' guest password');
                password.addEventListener('input', () => {
                    invalidateVerification(row);
                    updateState();
                });
                for (const input of [user, password]) {
                    const column = element('div', 'bulk-credential-field');
                    column.append(input);
                    fields.append(column);
                }
                const checkLogin = element('button', 'btn btn-outline-primary btn-sm', 'Check login');
                checkLogin.type = 'button';
                checkLogin.setAttribute('aria-label', 'Check login to ' + row.name);
                checkLogin.addEventListener('click', () => {
                    if (editor.signal.aborted || submitting || activeChecks.has(row) || profileError(row)) return;
                    manualChecks.set(row, profileFor(row));
                    updateState();
                });
                fields.append(checkLogin);
                row.checkLogin = checkLogin;
                override.append(fields);
                const credentialFeedback = element('p', 'small mb-3 bulk-credential-result');
                credentialFeedback.setAttribute('role', 'status');
                credentialFeedback.setAttribute('aria-live', 'polite');
                card.append(override, credentialFeedback);
                row.credentialFeedback = credentialFeedback;
                row.credentialDetails = override;
                row.password = password;
            } else {
                row.password = null;
                row.checkLogin = null;
                row.credentialDetails = null;
                row.credentialFeedback = null;
            }
            addNicTable(card, row);
            cards.append(card);
        }
        updateState();
        void autoVerifySelected();
        void lookUpSelectedNetworks();
    }

    function profileError(row) {
        if (row.refreshingSource) return 'Checking VMware power, Tools and networks…';
        const plan = profileFor(row);
        if (!plan) return pickers[row.family]?.value ? 'Waiting for the selected template.' : 'Choose a template.';
        if (automatic(row) && !automationAvailability.vcenterConfigured)
            return 'Configure vCenter in Migration settings before automatic migration.';
        if (automatic(row) && !canOfferAutomation(row.vm))
            return 'Automatic migration requires a supported guest, VMware power on and running VMware Tools.';
        if (row.nics.some(nic => !macPattern.test(nic.sourceMac)) ||
            new Set(row.nics.map(nic => nic.sourceMac.toLowerCase())).size !== row.nics.length)
            return 'The source NIC MAC addresses are missing or duplicated. Review this VM individually.';
        return '';
    }

    function mappingError(row) {
        const { capabilities, bridges = [], failed } = destination(row);
        if (!capabilities)
            return failed ? 'Destination capabilities are unavailable.' : 'Waiting for destination capabilities.';
        const explicitMacs = row.nics.filter(nic => macModeFor(row, nic) !== 'Auto')
            .map(nic => destinationMacFor(row, nic));
        if (explicitMacs.some(mac => !unicastMacPattern.test(mac) || mac === '00:00:00:00:00:00'))
            return 'Enter a valid unicast Proxmox MAC, using the format 02:00:00:00:00:01.';
        if (new Set(explicitMacs.map(mac => mac.toLowerCase())).size !== explicitMacs.length)
            return 'Use a different Proxmox MAC for each NIC on this VM.';
        if (row.nics.some(nic => !bridges.includes(nic.bridge))) return 'Select a Proxmox bridge for every NIC.';
        if (row.nics.some(nic => nic.invalidVlan || nic.vlan &&
            (!Number.isInteger(Number(nic.vlan)) || Number(nic.vlan) < 1 || Number(nic.vlan) > 4094)))
            return 'Enter a VLAN from 1 to 4094 or leave it blank.';
        try { buildItem(row); }
        catch (error) { return error.message; }
        return '';
    }

    function canQueue(row) {
        return !profileError(row) && (!automatic(row) || currentProof(row)) && !mappingError(row);
    }

    // Allow an explicit Add click to renew an expired saved-credential
    // proof even after its idle renewal allowance is exhausted. Actual
    // submission still requires a current proof with the existing margin.
    function canPrepareQueue(row) {
        return !row.verifying && !manualChecks.has(row) &&
            !profileError(row) && !mappingError(row) &&
            (!automatic(row) || currentProof(row) || renewableProof(row));
    }

    function setActivityStatus(node, message, activity = false, busy = false) {
        if (node.textContent !== message) node.textContent = message;
        node.classList.toggle('migration-activity', activity);
        if (busy) node.setAttribute('aria-busy', 'true');
        else node.removeAttribute('aria-busy');
    }

    function waitingForCredentialCheck(row) {
        if (!automatic(row) || row.verifying || profileError(row)) return false;
        if (manualChecks.has(row) && manualChecks.get(row) === profileFor(row)) return true;
        if (row.proof) return canDispatchProofRenewal(row);
        return row.credentialState !== 'failed' && !row.overrideOpen &&
            !row.credentialDetails?.open && row.credentialAttemptedFor !== profileFor(row);
    }

    function updateState() {
        const pending = selectedPending();
        for (const row of rows)
            if (row.pendingProofRenewal && !canDispatchProofRenewal(row))
                cancelPendingProofRenewal(row);
        if (!submitting && !preparingQueue && !editor.signal.aborted &&
            document.visibilityState === 'visible')
            for (const row of pending) markProofRenewal(row);
        for (const family of families) {
            if (!templates[family]) continue; // Loading and error messages belong to the picker request.
            const feedback = byId('bulk-' + family.toLowerCase() + '-template-status');
            const selected = pending.filter(row => row.family === family && automatic(row));
            const checking = selected.filter(row => row.verifying).length;
            const waiting = selected.filter(waitingForCredentialCheck).length;
            const message = [checking ? 'Checking credentials: ' + checking : '',
                waiting ? 'Waiting for credential check: ' + waiting : ''].filter(Boolean).join(' · ');
            setActivityStatus(feedback, message, checking + waiting > 0, checking > 0);
        }
        loadSelectedTagPolicies();
        for (const row of selectedRows()) {
            updateTagNotice(row);
            if (row.credentialFeedback?.isConnected) {
                const verified = currentProof(row);
                const checking = row.verifying === true;
                const failed = row.credentialState === 'failed';
                const expired = row.proof && !verified;
                const waiting = waitingForCredentialCheck(row);
                const credentialMessage = checking ? row.renewingProof ? 'Rechecking guest credentials…' : 'Checking guest credentials…'
                    : waiting ? row.renewingProof ? 'Waiting to recheck expired credentials…' : 'Waiting for credential check…'
                    : verified ? 'Creds OK' + (row.proof.release ? ' · ' + row.proof.release +
                        (row.proof.bundle ? ' · offline bundle ' + row.proof.bundle : row.proof.driver ? ' · VirtIO drivers' : '') : '')
                    : failed ? 'Credential check failed: ' + (row.credentialError || 'Verify the username and password.')
                    : expired ? 'Credential verification expired. Check again.'
                    : 'Credentials not checked yet.';
                row.credentialFeedback.className = 'small mb-3 bulk-credential-result ' +
                    (checking ? 'is-checking' : verified ? 'text-success fw-semibold' :
                        failed || expired ? 'text-danger fw-semibold' : 'text-muted');
                setActivityStatus(row.credentialFeedback, credentialMessage, checking || waiting, checking);
            }
            if (!row.feedback?.isConnected) continue;
            const ready = !row.queuedHere && !row.verifying && canQueue(row);
            const blockingError = profileError(row) || mappingError(row);
            const credentialRequiredMessage = 'Verify guest credentials before queueing.';
            const message = blockingError ||
                (ready ? automatic(row) ? 'Ready to queue.' :
                    'Ready to queue. Shut down VMware before pressing Play.'
                : automatic(row) ? renewableProof(row) && !row.renewingProof
                    ? 'Credentials will be rechecked before queueing.'
                    : credentialRequiredMessage
                    : 'Review the VM and network mappings.');
            if (row.feedback.textContent !== message) row.feedback.textContent = message;
            row.feedback.className = message === credentialRequiredMessage
                ? 'small mb-2 text-muted fw-bold'
                : 'small mb-2 ' + (ready ? 'text-success fw-semibold' :
                    blockingError ? 'text-danger fw-semibold' : 'text-muted');
        }
        for (const row of pending)
            if (row.checkLogin) {
                row.checkLogin.disabled = row.verifying || row.refreshingSource || activeChecks.has(row) || manualChecks.has(row) || submitting;
                row.checkLogin.textContent = row.verifying ? 'Checking…' : manualChecks.has(row) ? 'Waiting…' : 'Check login';
            }
        addButton.disabled = submitting || preparingQueue || !latestOwnership || !pending.length ||
            !pending.every(canPrepareQueue);
        const visible = rows.filter(row => !row.check.disabled && !row.tr.hidden);
        selectVisible.disabled = !visible.length;
        selectVisible.checked = visible.length > 0 && visible.every(row => row.check.checked);
        selectVisible.indeterminate = visible.some(row => row.check.checked) && !selectVisible.checked;
        const hiddenSelected = pending.filter(row => row.tr.hidden).length;
        const unavailable = rows.filter(row => row.check.disabled && !row.tr.hidden).length;
        const summary = pending.length + ' selected' +
            (hiddenSelected ? ' · ' + hiddenSelected + ' outside filters' : '') +
            (unavailable ? ' · ' + unavailable + ' unavailable' : '');
        if (sourceSummary.textContent !== summary) sourceSummary.textContent = summary;
        scheduleChecks();
    }

    function applySourceFilters() {
        const query = search.value.trim().toLowerCase(), guestOs = guestOsFilter.value;
        for (const row of rows) {
            const osMatches = !guestOs || guestOs === 'family:' + row.family || guestOs === 'os:' + row.guestOs;
            row.tr.hidden = !osMatches || !row.filter.includes(query);
        }
        sourceEmpty.hidden = !rows.length || rows.some(row => !row.tr.hidden);
        updateState();
    }

    search.addEventListener('input', applySourceFilters);
    guestOsFilter.addEventListener('change', applySourceFilters);
    guestOsSort.addEventListener('click', () => {
        guestOsSortDirection = guestOsSortDirection === 1 ? -1 : 1;
        const ascending = guestOsSortDirection === 1;
        const sorted = rows.slice().sort((a, b) =>
            guestOsSortDirection * guestOsCollator.compare(a.guestOs, b.guestOs) ||
            guestOsCollator.compare(a.name, b.name));
        for (const row of sorted) sourceBody.append(row.tr);
        byId('bulk-guest-os-heading').setAttribute('aria-sort', ascending ? 'ascending' : 'descending');
        byId('bulk-guest-os-sort-direction').textContent = ascending ? '↑' : '↓';
        guestOsSort.setAttribute('aria-label', 'Sort by guest OS ' + (ascending ? 'descending' : 'ascending'));
    });
    selectVisible.addEventListener('change', () => {
        for (const row of rows)
            if (!row.check.disabled && !row.tr.hidden) row.check.checked = selectVisible.checked;
        renderSelection();
    });

    for (const family of families) {
        const picker = pickers[family];
        const feedback = byId('bulk-' + family.toLowerCase() + '-template-status');
        picker.addEventListener('change', async () => {
            templateLoads[family]?.abort();
            const load = new AbortController();
            templateLoads[family] = load;
            templates[family] = null;
            for (const row of rows.filter(row => row.family === family && !row.queuedHere)) {
                invalidateVerification(row);
                row.username = null;
                row.overrideOpen = false;
                row.credentialAttemptedFor = null;
            }

            const [id, version] = picker.value.split(':');
            setActivityStatus(feedback, id ? 'Loading template…' : '', !!id, !!id);
            renderSelection();
            if (!id) return;

            try {
                const plan = await request(form.dataset.templatesUrl + encodeURIComponent(id) + '/Apply', {
                    query: { version },
                    signal: AbortSignal.any([editor.signal, load.signal])
                });
                if (editor.signal.aborted || load.signal.aborted) return;
                if (plan.guestFamily !== family)
                    throw new Error('Choose a template saved for ' + family + ' VMs.');
                templates[family] = plan;
                setActivityStatus(feedback, '');
            } catch (error) {
                if (editor.signal.aborted || load.signal.aborted) return;
                picker.value = '';
                setActivityStatus(feedback, error.message);
            }
            renderSelection();
        });
    }

    function resolveNetworks(row, networks, refresh = false) {
        const labels = new Map((networks || []).map(nic => [
            sourceNetworkMacKey(first(nic, 'mac', 'Mac')), first(nic, 'name', 'Name')
        ]));
        let matched = 0;
        for (const nic of row.nics) {
            const resolved = labels.get(sourceNetworkMacKey(nic.sourceMac));
            if (!resolved) continue;
            matched++;
            if (resolved === nic.source || (!refresh && !sourceNetworkMissing(nic.source))) continue;
            if (refresh && !nic.bridgeTouched && !sourceNetworkMissing(nic.source)) {
                nic.bridge = '';
                if (nic.bridgeSelect) nic.bridgeSelect.value = '';
            }
            nic.source = resolved;
            if (nic.sourceCell) nic.sourceCell.textContent = resolved;
            matchSourceBridge(row, nic);
        }
        showNetworkLookupState(row);
        return matched;
    }

    function applySourcePowerAndTools(row, power, tools) {
        const previous = [first(row.vm, 'powerStatus', 'PowerStatus'), first(row.vm, 'vmwareToolsStatus', 'VmwareToolsStatus')];
        if (normalizedVmStatus(previous[0]) !== normalizedVmStatus(power) ||
            normalizedVmStatus(previous[1]) !== normalizedVmStatus(tools)) {
            invalidateVerification(row);
            row.credentialAttemptedFor = null;
        }
        row.vm.powerStatus = power;
        row.vm.vmwareToolsStatus = tools;
        row.powerCell.replaceChildren(powerStatusDot(row.vm));
    }

    async function refreshSourceStatus(row) {
        if (editor.signal.aborted || submitting || row.refreshingSource || row.queuedHere || row.submitted) return;
        row.refreshingSource = true;
        row.sourceRefreshFailed = false;
        row.sourceRefreshMessage = 'Checking VMware power, Tools and networks…';
        displaySourceStatus(row);
        updateState();
        try {
            const data = await request(form.dataset.sourceNetworksUrl, {
                body: { name: row.name, biosUuid: row.uuid, includeStatus: true }, timeout: 35000
            });
            applySourcePowerAndTools(row, data.powerStatus || 'Unknown', data.vmwareToolsStatus || 'Unknown');
            row.networkChecked = true;
            row.networkLookupError = '';
            const matched = resolveNetworks(row, data.sourceNetworks, true);
            const tools = String(data.vmwareToolsStatus || 'Unknown').replaceAll('_', ' ').toLowerCase();
            row.sourceRefreshMessage = powerStatusLabel(row.vm) + ' · VMware Tools ' + tools +
                (row.nics.length ? ' · VMware network names refreshed: ' + matched + '/' + row.nics.length : '');
        } catch (error) {
            if (editor.signal.aborted) return;
            applySourcePowerAndTools(row, 'Unknown', 'Unknown');
            row.sourceRefreshFailed = true;
            row.sourceRefreshMessage = 'VMware status and networks could not be refreshed. ' + error.message;
        } finally {
            row.refreshingSource = false;
            if (!editor.signal.aborted) {
                displaySourceStatus(row);
                updateState();
                void autoVerifySelected();
                void lookUpSelectedNetworks();
            }
        }
    }

    async function lookupSourceNetworks(row) {
        if (editor.signal.aborted || row.refreshingSource || row.networkPending || row.networkChecked ||
            !row.nics.some(nic => sourceNetworkMissing(nic.source))) return;
        row.networkPending = true;
        row.networkLookupError = '';
        showNetworkLookupState(row);
        try {
            const data = await request(form.dataset.sourceNetworksUrl, {
                body: { name: row.name, biosUuid: row.uuid }, timeout: 35000
            });
            resolveNetworks(row, data.sourceNetworks);
            row.networkLookupError = row.nics.some(nic => sourceNetworkMissing(nic.source))
                ? 'vCenter returned no name for one or more VMware networks. Identify the remaining adapters by MAC.'
                : '';
        } catch {
            if (editor.signal.aborted) return;
            row.networkLookupError = 'VMware network names are unavailable. Identify the adapters by MAC.';
        } finally {
            row.networkPending = false;
            if (!editor.signal.aborted) {
                row.networkChecked = true;
                showNetworkLookupState(row);
            }
        }
    }

    function networkLookupPending(row) {
        return !row.networkChecked && !row.refreshingSource && !row.networkPending &&
            (!automatic(row) || !row.verifying && row.credentialAttemptedFor === profileFor(row)) &&
            row.nics.some(nic => sourceNetworkMissing(nic.source));
    }

    // One continuously refilled pool for credential checks and network lookups.
    // Count canceled requests until their promises settle, even if a row has
    // already changed template or been deselected.
    function scheduleChecks() {
        if (editor.signal.aborted || pumpScheduled) return;
        pumpScheduled = true;
        queueMicrotask(() => {
            pumpScheduled = false;
            pumpChecks();
        });
    }

    function pumpChecks() {
        if (editor.signal.aborted || submitting) return;
        const limit = queueStateKnown && latestOwnership?.running === false
            ? BULK_CREDENTIAL_CHECKS : BULK_CHECKS_WHILE_RUNNING;
        while (activeChecks.size < limit) {
            const candidates = selectedPending().filter(row => !activeChecks.has(row));
            const row = candidates.find(row => manualChecks.has(row) && manualChecks.get(row) === profileFor(row) &&
                automatic(row) && !profileError(row)) ||
                candidates.find(waitingForCredentialCheck) ||
                candidates.find(networkLookupPending);
            if (!row) return;

            const force = manualChecks.has(row) && manualChecks.get(row) === profileFor(row);
            const verify = force || waitingForCredentialCheck(row);
            activeChecks.add(row);
            if (verify) {
                // Recheck the explicit renewal reason at dispatch, not just
                // when updateState schedules it. Hidden/idle rows cannot
                // slip through the normal first-check path.
                if (!force && row.proof && !canDispatchProofRenewal(row)) {
                    activeChecks.delete(row);
                    cancelPendingProofRenewal(row);
                    continue;
                }
                if (!force && row.pendingProofRenewal === 'background')
                    row.backgroundRenewedAtActivity = userActivityGeneration;
                row.pendingProofRenewal = null;
                manualChecks.delete(row);
                row.credentialAttemptedFor = profileFor(row);
            }
            const operation = verify ? checkRow(row, force) : lookupSourceNetworks(row);
            void operation.finally(() => {
                activeChecks.delete(row);
                if (!editor.signal.aborted) updateState();
            });
        }
    }

    function lookUpSelectedNetworks() { scheduleChecks(); }
    function autoVerifySelected() { scheduleChecks(); }

    async function checkRow(row, force = false) {
        if (editor.signal.aborted || row.verifying || profileError(row)) return;
        const plan = profileFor(row);
        const identity = { name: row.name, biosUuid: row.uuid };
        if (!automatic(row)) {
            await lookupSourceNetworks(row);
            return;
        }
        if (currentProof(row) && !force) return;
        if (force) { row.proof = null; row.renewingProof = false; }
        const templateUsername = String(plan.guestUsername || '').trim();
        const username = String(row.username ?? templateUsername).trim();
        const password = row.password?.value || '';
        const useOverride = username !== templateUsername || !!password;
        if (useOverride && (!username || !password)) {
            row.credentialState = 'failed';
            row.credentialError = 'Enter both a username and a password for the credential override.';
            row.overrideOpen = true;
            if (row.credentialDetails) row.credentialDetails.open = true;
            updateState();
            return;
        }
        const verification = new AbortController();
        row.verificationRequest = verification;
        row.verifying = true;
        const credentials = useOverride ? { username, password } : {
            username: templateUsername, templateId: plan.id, templateVersion: plan.version
        };
        const linux = row.family === 'Linux';
        row.credentialState = 'checking';
        row.credentialError = '';
        updateState();
        try {
            const data = await request(linux ? form.dataset.linuxVerifyUrl : form.dataset.windowsVerifyUrl,
                {
                    body: { ...identity, ...credentials },
                    timeout: 450000,
                    signal: AbortSignal.any([editor.signal, verification.signal])
                });
            if (row.verificationRequest !== verification || verification.signal.aborted || profileFor(row) !== plan) return;
            if (typeof data.verificationToken !== 'string' || !data.verificationToken)
                throw new Error('Guest verification did not return a queue credential proof.');
            const expiresAt = Date.parse(data.expiresAtUtc);
            if (!Number.isFinite(expiresAt) || expiresAt <= Date.now())
                throw new Error('Guest verification returned an invalid or expired proof.');
            row.proof = { template: plan, token: data.verificationToken, release: data.verifiedRelease,
                driver: data.resolvedDriverSet, bundle: data.resolvedLinuxBundle,
                savedCredentials: !useOverride, expiresAt };
            row.renewingProof = false;
            resolveNetworks(row, data.sourceNetworks);
            row.networkChecked = true;
            row.credentialState = 'ok';
            row.credentialError = '';
            showNetworkLookupState(row);
        } catch (error) {
            if (editor.signal.aborted || verification.signal.aborted) return;
            row.proof = null;
            row.renewingProof = false;
            row.credentialState = 'failed';
            row.credentialError = error.message;
            row.overrideOpen = true;
            if (row.credentialDetails) {
                row.credentialDetails.open = true;
            }
        } finally {
            if (row.verificationRequest === verification) {
                row.verificationRequest = null;
                row.verifying = false;
                if (row.password) row.password.value = '';
                if (!editor.signal.aborted) updateState();
            }
        }
    }

    function buildItem(row) {
        const { capabilities } = destination(row);
        if (!capabilities) throw new Error('Destination capabilities are unavailable.');
        const options = profileFor(row).options;
        const vm = row.vm, auto = automatic(row), prep = !auto && options.PrepareVirtio === true;
        if (auto && options.GuestPrepOperations?.includes('EnableHa') && capabilities.haAvailable !== true)
            throw new Error('HA is unavailable on the destination cluster. Choose a template without HA.');
        const diskMode = options.DiskMode ?? 0;
        const bootOnSata = prep || auto && row.proof?.release === 'Windows Server 2012 R2';
        const sourceDisks = first(vm, 'disks', 'Disks') || [];
        const disks = sourceDisks.map((disk, index) => ({
            source: first(disk, 'source', 'Source'), sizeGiB: first(disk, 'sizeGiB', 'SizeGiB') ?? null,
            storage: first(disk, 'storage', 'Storage') || '',
            bus: bootOnSata && index === 0 ? 'sata' : auto || prep ? 'scsi' : options.DiskBus ?? 'scsi',
            index
        }));
        if (!disks.length || disks.some(disk => !disk.source || disk.index > diskLimits[disk.bus]))
            throw new Error('The source disk layout cannot use this template. Review the VM individually.');
        const cpuType = options.CpuType ?? capabilities.defaultCpuType ?? 'x86-64-v2-AES';
        const release = row.proof?.release;
        const minimumTier = ['CentOS Stream 10', 'Rocky Linux 10', 'Red Hat Enterprise Linux 10'].includes(release)
            ? 3 : release === 'Red Hat Enterprise Linux 9' ? 2 : 0;
        const tiers = { 'x86-64-v2-AES': 2, 'x86-64-v3': 3, 'x86-64-v4': 4 };
        if (auto && minimumTier > 0 &&
            (!capabilities.cpuDefaultVerified || (tiers[cpuType] || 0) < minimumTier ||
                (tiers[cpuType] || 0) > (tiers[capabilities.defaultCpuType] || 0)))
            throw new Error('This guest requires a verified cluster CPU of x86-64-v' + minimumTier + ' or newer.');
        const mountVirtioIso = !auto && options.MountVirtioIso === true;
        const virtioIsoName = mountVirtioIso ? options.VirtioIsoName : '';
        if (mountVirtioIso) {
            const iso = (capabilities.virtioIsos || []).find(iso => iso.value === virtioIsoName);
            if (!iso) throw new Error('The template ISO is unavailable on the destination.');
            const version = virtioIsoVersion(iso.value) || virtioIsoVersion(iso.label);
            if (legacyWindowsSataCandidate(vm) && (!version || version.length < 3 ||
                compareVirtioIsoVersions(version.slice(0, 3), [0, 1, 215]) > 0))
                throw new Error('Windows Server 2012 R2 requires a VirtIO ISO at or below 0.1.215.');
        }
        const memoryMiB = options.MemoryMiB ?? first(vm, 'memoryMiB', 'MemoryMiB') ?? null;
        const sockets = options.Sockets ?? 1, cores = options.Cores ?? scanTotalVcpu(vm);
        if (auto && (!memoryMiB || !cores || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$/.test(row.name)))
            throw new Error('Automatic migration requires a valid VM name, memory and CPU topology. Review the VM individually.');
        const friendlyType = pickOsValueFromGuestString(first(vm, 'guestOs', 'GuestOs'));
        const osType = row.family === 'Linux' ? 'l26' : friendlyType !== 'other' ? friendlyType :
            pickOsValueFromGuestString(first(vm, 'guestOsRaw', 'GuestOsRaw'));
        return {
            automated: auto, outputDiskMode: diskMode, unmapSourceVmdks: diskMode === 0 && options.UnmapSourceVmdks === true,
            proxmoxTags: options.ProxmoxTags ?? '', name: row.name, uuid: row.uuid, vmxPath: row.vmxPath,
            uefi: deriveUefi(vm), osType, cpuType, memoryMiB, sockets, cores,
            prepareVirtio: prep, mountVirtioIso, virtioIsoName,
            scsiController: auto || prep ? 'virtio-scsi-single' :
                options.ScsiController ?? first(vm, 'scsiController', 'ScsiController') ?? 'lsi',
            disks, sourceNicMacs: row.nics.map(nic => nic.sourceMac),
            autoNicMacIndexes: row.nics.flatMap((nic, index) => macModeFor(row, nic) === 'Auto' ? [index] : []),
            nics: row.nics.map(nic => ({
                mac: destinationMacFor(row, nic), bridge: nic.bridge, vlan: nic.vlan ? Number(nic.vlan) : null,
                model: auto || prep ? 'virtio' : options.TargetNicModel ?? 'virtio'
            })),
            ...(auto ? { nativeQcow2Override: true, guestPrepOperations: options.GuestPrepOperations,
                guestVerificationToken: row.proof?.token } : {})
        };
    }

    function setSourceOwnership(row, queued, submitted) {
        if (row.queuedHere === queued && row.submitted === submitted) return false;
        row.queuedHere = queued;
        row.submitted = submitted;
        row.check.disabled = queued || submitted || !!row.baseBlockReason;
        displaySelectionAvailability(row);
        displaySourceStatus(row);
        if (queued || submitted) {
            row.check.checked = false;
            invalidateVerification(row);
            row.credentialAttemptedFor = null;
            if (row.password) row.password.value = '';
        }
        return true;
    }

    function applyQueueOwnership(ownership) {
        const queued = sourceKeys(ownership.queued), pending = sourceKeys(ownership.pending);
        latestOwnership = ownership;
        queueStateKnown = typeof ownership.running === 'boolean';
        queueStatus.textContent = '';
        let changed = false;
        for (const row of rows) {
            const inQueue = matchesSource(queued, row.vmxPath, row.uuidKey);
            const submitted = !inQueue && matchesSource(pending, row.vmxPath, row.uuidKey);
            if (setSourceOwnership(row, inQueue, submitted)) changed = true;
        }
        if (changed) renderSelection();
        else updateState();
    }

    async function refreshQueueOwnership() {
        if (editor.signal.aborted || submitting || queueRefreshRunning || document.hidden) return;
        queueRefreshRunning = true;
        const version = submissionVersion;
        try {
            const ownership = await request(form.dataset.queuedSourcesUrl, { timeout: 12000 });
            if (!submitting && version === submissionVersion) applyQueueOwnership(ownership);
        } catch {
            queueStateKnown = false;
            if (!editor.signal.aborted && !latestOwnership)
                queueStatus.textContent = 'Migration queue status is unavailable. BareProx will retry.';
        } finally {
            queueRefreshRunning = false;
        }
    }

    // Compare the reviewed queue payload except for the replaceable proof.
    // Never auto-submit a different selection or changed template/mapping.
    function queueReviewFingerprint(selected) {
        return JSON.stringify(selected.map(row => {
            const item = buildItem(row);
            delete item.guestVerificationToken;
            return { target: row.target, item };
        }));
    }

    async function renewProofsBeforeQueue(selected) {
        if (!selected.some(row => automatic(row) && !currentProof(row, PROOF_QUEUE_MARGIN_MS)))
            return true;
        const plans = selected.map(profileFor);
        const fingerprint = queueReviewFingerprint(selected);
        preparingQueue = true;
        try {
            while (!editor.signal.aborted) {
                const nowSelected = selectedPending();
                if (nowSelected.length !== selected.length ||
                    selected.some((row, i) => row !== nowSelected[i] || plans[i] !== profileFor(row)) ||
                    selected.some(row => profileError(row) || mappingError(row)) ||
                    queueReviewFingerprint(selected) !== fingerprint) {
                    setActivityStatus(status, 'Selection or settings changed. Review before queueing.');
                    return false;
                }

                const stale = selected.filter(row => automatic(row) && !currentProof(row, PROOF_QUEUE_MARGIN_MS));
                if (!stale.length) {
                    setActivityStatus(status, '');
                    return true;
                }
                for (const row of stale) {
                    // Password overrides are never retained for automatic renewal.
                    // Failed checks must be handled explicitly by the operator.
                    if (row.credentialState === 'failed' || row.overrideOpen || row.credentialDetails?.open ||
                        (!row.renewingProof && !renewableProof(row))) {
                        setActivityStatus(status, 'Check credentials for ' + row.name + ' before queueing.');
                        return false;
                    }
                    markProofRenewal(row, PROOF_QUEUE_MARGIN_MS, true);
                }
                setActivityStatus(status, 'Rechecking ' + stale.length + ' expired credentials before queueing…', true, true);
                updateState();
                // Only wait on browser state; all verification requests go through the pool.
                await new Promise(resolve => setTimeout(resolve, 250));
            }
            return false;
        } finally {
            preparingQueue = false;
            // Do not leave an undispatched explicit renewal with permission
            // to bypass visibility after this submission has ended.
            for (const row of selected)
                if (row.pendingProofRenewal === 'queue') cancelPendingProofRenewal(row);
            if (!editor.signal.aborted) updateState();
        }
    }

    addButton.addEventListener('click', async () => {
        if (editor.signal.aborted || submitting || preparingQueue || !latestOwnership) return;
        const selected = selectedPending();
        if (!selected.length || !selected.every(canPrepareQueue)) {
            status.textContent = 'All selected VMs must be ready before they can be added.';
            return;
        }
        if (selected.length > 50) {
            status.textContent = 'Select up to 50 VMs per queue job.';
            return;
        }

        if (!await renewProofsBeforeQueue(selected) || editor.signal.aborted) return;
        const stillSelected = selectedPending();
        if (stillSelected.length !== selected.length ||
            selected.some((row, i) => row !== stillSelected[i] || !canQueue(row) ||
                row.verifying || manualChecks.has(row) ||
                (automatic(row) && !currentProof(row, PROOF_QUEUE_MARGIN_MS)))) {
            setActivityStatus(status, 'Review the selected VMs before queueing.');
            return;
        }

        const entries = selected.map(row => ({ target: row.target, item: buildItem(row) }));
        const body = JSON.stringify({ entries });
        if (new TextEncoder().encode(body).byteLength > 256 * 1024) {
            status.textContent = 'This queue job is too large. Select fewer VMs and retry.';
            return;
        }

        submitting = true;
        datastorePicker.disabled = datastoreRefresh.disabled = true;
        status.textContent = 'Submitting queue job…';
        updateState();
        try {
            // The explicit handoff is separate from the editor's read and verify requests.
            const response = await request(form.dataset.addUrl, { body, signal: null });
            if (editor.signal.aborted) return;
            if (!response.jobUrl) throw new Error('Queue job acknowledgement missing.');
            submissionVersion++;
            for (const row of selected) setSourceOwnership(row, false, true);
            renderSelection();
            status.textContent = '';
        } catch (error) {
            if (editor.signal.aborted) return;
            status.textContent = error.rejected ? error.message :
                'Submission could not be confirmed. Check the migration queue before submitting these VMs again.';
        } finally {
            submitting = false;
            datastorePicker.disabled = datastoreRefresh.disabled = false;
            if (!editor.signal.aborted) {
                updateState();
                void refreshQueueOwnership();
            }
        }
    });

    async function loadInventory() {
        try {
            const inventory = await request(form.dataset.inventoryUrl);
            // Every displayed source retains its exact configured target.
            // In All mode no first-datastore capability or admission fallback.
            for (const vm of inventory.items || []) {
                const target = targetById.get(Number(first(vm, 'migrationSelectionId', 'MigrationSelectionId')));
                if (target) addSource(vm, target);
            }
            if (latestOwnership) applyQueueOwnership(latestOwnership);
            const guestOperatingSystems = [...new Set(rows.map(row => row.guestOs))].sort(guestOsCollator.compare);
            for (const guestOs of guestOperatingSystems) guestOsFilter.add(new Option(guestOs, 'os:' + guestOs));
            guestOsSort.disabled = rows.length < 2;
            inventoryStatus.textContent = inventory.error || (rows.length ? '' :
                'No source VMs found in the selected datastore scope.');
            applySourceFilters();
        } catch (error) {
            if (!editor.signal.aborted) inventoryStatus.textContent = 'Could not load source VMs. ' + error.message;
        }
    }

    async function loadCapabilities() {
        // Limit simultaneous capability requests; a failed host must not
        // prevent ready VMs from another datastore using their own capabilities.
        let next = 0;
        const warnings = [];
        async function loadNext() {
            while (!editor.signal.aborted && next < targets.length) {
                const target = targets[next++];
                const id = Number(target.id);
                try {
                    const capabilities = await request(form.dataset.capabilitiesUrl,
                        { query: { selectionId: id }, timeout: 60000 });
                    const bridges = [...new Set((capabilities.bridges || []).map(bridge => bridge.name).filter(Boolean))];
                    capabilitiesById.set(id, { capabilities, bridges });
                    if (!bridges.length) warnings.push(targetLabel(target) + ': no bridges found.');
                } catch (error) {
                    if (editor.signal.aborted) return;
                    capabilitiesById.set(id, { failed: true });
                    warnings.push(targetLabel(target) + ': capabilities unavailable.');
                }
                for (const row of rows.filter(row => Number(row.target.id) === id))
                    for (const nic of row.nics)
                        if (nic.bridgeSelect) populateBridgeOptions(row, nic);
                capabilityStatus.textContent = 'Destination capabilities: ' + capabilitiesById.size + '/' + targets.length +
                    (warnings.length ? ' · ' + warnings.join(' ') : '');
                updateState();
            }
        }
        await Promise.all(Array.from({ length: Math.min(3, targets.length) }, loadNext));
        if (!editor.signal.aborted)
            capabilityStatus.textContent = warnings.join(' ');
    }

    window.addEventListener('pagehide', () => {
        editor.abort();
        for (const row of rows) {
            row.proof = null;
            if (row.password) row.password.value = '';
        }
    }, { once: true });
    window.addEventListener('pageshow', event => {
        if (event.persisted && editor.signal.aborted) location.reload();
    });
    datastorePicker.addEventListener('change', () => {
        if (!submitting) datastoreForm.requestSubmit();
    });
    datastoreForm.addEventListener('submit', event => {
        if (submitting) event.preventDefault();
    });
    form.addEventListener('submit', event => event.preventDefault());
    const stateTimer = setInterval(updateState, 15000);
    const ownershipTimer = setInterval(() => { void refreshQueueOwnership(); }, 5000);
    editor.signal.addEventListener('abort', () => {
        clearInterval(stateTimer);
        clearInterval(ownershipTimer);
    }, { once: true });
    // Real operator activity resets the per-row idle allowance. Do not
    // start a renewal from this capture handler: an Add click must reach
    // its explicit pre-submission renewal path first.
    function recordUserActivity(event) {
        if (event.isTrusted) userActivityGeneration++;
    }
    for (const type of ['input', 'click'])
        document.addEventListener(type, recordUserActivity, { capture: true, signal: editor.signal });
    document.addEventListener('visibilitychange', () => {
        updateState();
        void refreshQueueOwnership();
    }, { signal: editor.signal });
    updateState();
    void loadInventory();
    void loadCapabilities();
    void refreshQueueOwnership();
    for (const family of families) void loadChoices(family);
})();
