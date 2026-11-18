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
    const data = JSON.parse(document.getElementById('template-editor-data').textContent);
    const plan = data.Plan, saved = plan.Options || {};
    const field = id => document.getElementById(id), form = field('template-editor');
    const includeTags = field('template-include-tags'), tagField = field('template-vm-tags');
    const catalogTarget = field('template-tag-catalog-target');
    const includeTagsField = field('template-include-tags-field');
    includeTags.checked = saved.ProxmoxTags != null;
    let tagState = { mode: null, hasSelections: false, hasDraft: false };
    function renderTagVisibility() {
        const hide = tagState.mode === 'none' && !tagState.hasSelections && !tagState.hasDraft;
        includeTagsField.hidden = hide;
        tagField.hidden = hide || !includeTags.checked;
        // With several destinations keep the catalog selector available so
        // a reusable template can browse another cluster's allowed tags.
        field('template-tags-section').hidden = hide && catalogTarget.options.length <= 1;
    }
    const vmTags = window.createMigrationVmTagPicker(tagField, data.TagsUrl, {
        template: true,
        onRender: state => { tagState = state; renderTagVisibility(); }
    });
    vmTags.setValue(saved.ProxmoxTags);
    function updateTagVisibility() {
        renderTagVisibility();
        vmTags.setDisabled(!includeTags.checked);
    }
    function loadTagCatalog() {
        void vmTags.load(catalogTarget.value || undefined);
    }
    includeTags.addEventListener('change', updateTagVisibility);
    catalogTarget.addEventListener('change', loadTagCatalog);
    updateTagVisibility();
    loadTagCatalog();
    const labels = {
        InstallGuestAgentAndDrivers: 'Install QEMU Guest Agent and drivers',
        UninstallVmwareTools: 'Uninstall VMware Tools',
        OnlineDisks: 'Online disks',
        PreserveIpAddresses: 'Preserve IP addresses',
        RemoveUnwantedHardware: 'Remove unwanted hardware',
        RemoveVmciAfterFirstBoot: 'Remove VMware VMCI Bus Driver',
        EnableHa: 'Enable Proxmox HA after successful migration'
    };
    // Explicit columns, not alternating rows: the Windows cleanup choices
    // belong on the right while guest installation/removal stays on the left.
    const windowsPrepLeft = ['InstallGuestAgentAndDrivers', 'UninstallVmwareTools'];
    const windowsPrepRight = ['OnlineDisks', 'PreserveIpAddresses',
        'RemoveUnwantedHardware', 'RemoveVmciAfterFirstBoot', 'EnableHa'];
    // InjectVirtioScsi and pre-shutdown RemoveVmci remain internal
    // dependencies in saved plans, not standalone template checkboxes.
    const definitions = [
        ['CpuType', 'CPU type', 'select', data.Cpus],
        ['MemoryMiB', 'Memory (MiB)', 'number', 4],
        ['Sockets', 'CPU sockets', 'number', 1],
        ['Cores', 'Cores per socket', 'number', 1],
        ['ScsiController', 'SCSI controller', 'select', data.Scsi],
        ['DiskMode', 'Disk method — all disks', 'select', [
            { Value: 0, Label: 'Use existing VMDKs (fast)' }, { Value: 2, Label: 'Convert to QCOW2' }, { Value: 3, Label: 'Convert to RAW' }]],
        ['UnmapSourceVmdks', 'Disable VMDKs in the VMware VM after migration', 'boolean'],
        ['DiskBus', 'Disk bus — all disks', 'select', ['scsi', 'sata', 'virtio', 'ide'].map(v => ({ Value: v, Label: v.toUpperCase() }))],
        ['TargetNicModel', 'NIC model — all NICs', 'select', data.Nics],
        ['PrepareVirtio', 'Prepare for VirtIO', 'boolean']
    ];
    field('template-name').value = plan.Name || '';
    field('template-family').value = plan.GuestFamily || '';
    field('template-mode').value = !data.VCenterConfigured && plan.MigrationMode === 'Automatic'
        ? '' : plan.MigrationMode || 'Manual';
    field('template-mac-mode').value = saved.DefaultNicMacMode ?? 'Keep';
    field('template-user').value = plan.GuestUsername || '';
    field('template-password-help').textContent = data.HasSavedCredentials
        ? 'Password saved. Leave blank to keep it with the same username and guest OS.'
        : 'Enter the password to save with this template.';
    for (const [name, label, type, choices] of definitions) {
        const row = document.createElement('div'); row.className = 'col-md-6'; row.dataset.setting = name;
        const includeLabel = document.createElement('label'); includeLabel.className = 'form-check-label';
        const check = document.createElement('input'); check.type = 'checkbox'; check.className = 'form-check-input';
        check.id = 'include-' + name; check.checked = saved[name] !== null && saved[name] !== undefined;
        const wrapper = document.createElement('div'); wrapper.className = 'form-check mb-2';
        includeLabel.htmlFor = check.id; includeLabel.textContent = label; wrapper.append(check, includeLabel);
        const value = document.createElement(type === 'select' || type === 'boolean' ? 'select' : 'input');
        value.id = 'value-' + name; value.className = value.tagName === 'SELECT' ? 'form-select' : 'form-control';
        value.setAttribute('aria-label', label);
        if (type === 'boolean') value.add(new Option('Yes', 'true')), value.add(new Option('No', 'false'));
        else if (type === 'select')
            for (const option of choices) value.add(new Option(option.Label, String(option.Value)));
        else if (type === 'number') { value.type = 'number'; value.min = choices; value.max = 2147483647; value.step = 1; }
        else { value.type = 'text'; value.maxLength = 500; }
        if (saved[name] !== null && saved[name] !== undefined) value.value = String(saved[name]);
        else if (type === 'boolean') value.value = 'false';
        else if (type === 'number') value.value = name === 'MemoryMiB' ? '4096' : '1';
        row.append(wrapper, value);
        if (name === 'UnmapSourceVmdks') {
            const help = document.createElement('div');
            help.className = 'form-text';
            help.textContent = 'Applies when the migration uses existing VMDKs.';
            row.append(help);
        }
        const diskSetting = name === 'DiskMode' || name === 'UnmapSourceVmdks';
        field(diskSetting ? 'template-disk-settings' : 'template-settings').append(row);
        check.addEventListener('change', update);
        value.addEventListener('change', update);
    }
    const keepIso = '__keep_current_iso__';
    let isoLookupPending = false, isoLookupStarted = false, savePending = false;
    let availableIsos = new Set();
    const isoRow = document.createElement('div'); isoRow.className = 'col-md-6'; isoRow.id = 'template-iso-row';
    const isoLabel = document.createElement('label'); isoLabel.className = 'form-label'; isoLabel.htmlFor = 'template-iso';
    isoLabel.textContent = 'VirtIO drivers ISO';
    const isoSelect = document.createElement('select'); isoSelect.id = 'template-iso'; isoSelect.className = 'form-select';
    const isoStatus = document.createElement('div'); isoStatus.className = 'form-text'; isoStatus.setAttribute('role', 'status');
    const refreshIsos = document.createElement('button'); refreshIsos.type = 'button';
    refreshIsos.className = 'btn btn-link btn-sm p-0 mt-1'; refreshIsos.textContent = 'Refresh ISOs';
    isoRow.append(isoLabel, isoSelect, isoStatus, refreshIsos); field('template-settings').append(isoRow);
    const savedIso = saved.MountVirtioIso == null ? keepIso :
        saved.MountVirtioIso ? saved.VirtioIsoName || '__missing_saved_iso__' : '';
    function fillIsos(choices, selected) {
        availableIsos = new Set(choices.map(item => item.value));
        isoSelect.replaceChildren(new Option('Keep current ISO setting', keepIso), new Option('Do not mount an ISO', ''));
        for (const item of choices) isoSelect.add(new Option(item.label, item.value));
        if (selected !== keepIso && selected !== '' && !availableIsos.has(selected)) {
            const missing = new Option(selected === '__missing_saved_iso__'
                ? 'Saved ISO was not specified — choose an ISO' : 'Unavailable saved ISO: ' + selected, selected);
            missing.disabled = true; isoSelect.add(missing);
        }
        isoSelect.value = selected;
    }
    fillIsos([], savedIso);
    function syncIsoControls() {
        const automatic = field('template-mode').value === 'Automatic';
        isoRow.hidden = automatic;
        isoSelect.disabled = automatic || isoLookupPending || savePending;
        refreshIsos.disabled = isoLookupPending || savePending;
    }
    async function loadIsos(refresh = false) {
        if (isoLookupPending || savePending) return;
        isoLookupStarted = true; isoLookupPending = true; syncIsoControls();
        const selected = isoSelect.value;
        isoStatus.textContent = 'Looking up VirtIO ISOs…';
        try {
            const url = new URL(data.CapabilitiesUrl, window.location.href);
            if (refresh) url.searchParams.set('refresh', 'true');
            const response = await fetch(url, {
                credentials: 'same-origin', cache: 'no-store', redirect: 'error',
                headers: { Accept: 'application/json' }, signal: AbortSignal.timeout(60000)
            });
            if (!response.ok) throw new Error('ISO lookup failed. Check migration storage and try Refresh ISOs.');
            const capabilities = await response.json();
            if (capabilities.virtioIsoDiscoveryAvailable === false)
                throw new Error('VirtIO ISO inventory is unavailable. Check migration storage and try Refresh ISOs.');
            const list = capabilities.virtioIsos ?? capabilities.VirtioIsos;
            if (!Array.isArray(list)) throw new Error('ISO lookup returned an unexpected response.');
            const choices = [], seen = new Set();
            for (const item of list) {
                const value = String(item.value ?? item.Value ?? '');
                if (!value || seen.has(value)) continue;
                seen.add(value); choices.push({ value, label: String(item.label ?? item.Label ?? value) });
            }
            fillIsos(choices, selected);
            isoStatus.textContent = selected !== keepIso && selected !== '' && !availableIsos.has(selected)
                ? 'The saved ISO is unavailable. Choose a discovered ISO, keep the VM setting, or do not mount.'
                : choices.length ? 'ISOs from the configured migration storage, using the migration dialog lookup.'
                : 'No VirtIO ISOs found. You can keep the VM setting or choose not to mount an ISO.';
        } catch (error) {
            isoStatus.textContent = error.message || 'Could not look up ISOs. Try Refresh ISOs.';
        } finally { isoLookupPending = false; syncIsoControls(); }
    }
    refreshIsos.addEventListener('click', () => void loadIsos(true));
    let manualHardwareBeforeLock = null;
    function applyManualHardwareLocks(automatic) {
        const forced = { ScsiController: 'virtio-scsi-single', DiskBus: 'sata', TargetNicModel: 'virtio' };
        const forceVirtio = !automatic && field('include-PrepareVirtio').checked && field('value-PrepareVirtio').value === 'true';
        if (forceVirtio && !manualHardwareBeforeLock)
            manualHardwareBeforeLock = Object.keys(forced).map(name => ({
                name, value: field('value-' + name).value, included: field('include-' + name).checked
            }));
        else if (!forceVirtio && manualHardwareBeforeLock) {
            for (const prior of manualHardwareBeforeLock) {
                field('value-' + prior.name).value = prior.value;
                field('include-' + prior.name).checked = prior.included;
            }
            manualHardwareBeforeLock = null;
        }
        for (const [name, value] of Object.entries(forced)) {
            const include = field('include-' + name), control = field('value-' + name);
            if (forceVirtio) control.value = value;
            include.disabled = automatic || forceVirtio;
            control.disabled = automatic || forceVirtio || !include.checked;
        }
        field('manual-hardware-note').hidden = !forceVirtio;
    }
    let prepFamily = null;
    function renderPrep() {
        const family = field('template-family').value;
        if (prepFamily === family) return;
        const previous = prepFamily === null ? saved.GuestPrepOperations : null;
        prepFamily = family;
        const container = field('template-prep');
        container.replaceChildren();
        if (family) {
            const left = document.createElement('div'); left.className = 'col-md-6';
            const right = document.createElement('div'); right.className = 'col-md-6';
            container.append(left, right);
            const leftOperations = family === 'Linux'
                ? ['InstallGuestAgentAndDrivers']
                : windowsPrepLeft;
            const rightOperations = family === 'Linux'
                ? ['PreserveIpAddresses', 'EnableHa']
                : windowsPrepRight;
            for (const [column, operations] of [[left, leftOperations], [right, rightOperations]]) {
                for (const name of operations) {
                    const wrap = document.createElement('div'); wrap.className = 'form-check mb-3';
                    const check = document.createElement('input');
                    check.type = 'checkbox'; check.className = 'form-check-input';
                    check.value = name; check.id = 'template-prep-' + name;
                    check.checked = name === 'InstallGuestAgentAndDrivers' ||
                        (previous ? previous.includes(name) : name !== 'EnableHa');
                    // Automatic requires the guest software option. Linux keeps
                    // its existing fixed bundle of selected preparation steps.
                    check.disabled = name === 'InstallGuestAgentAndDrivers' || (family === 'Linux' && name !== 'EnableHa');
                    if (name === 'InstallGuestAgentAndDrivers')
                        check.title = 'Mandatory for Automatic migration; includes VirtIO SCSI preparation.';
                    check.addEventListener('change', updatePrepDependencies);
                    const label = document.createElement('label'); label.className = 'form-check-label';
                    label.htmlFor = check.id; label.textContent = labels[name];
                    wrap.append(check, label);
                    column.append(wrap);
                }
            }
        }
        field('template-prep-help').textContent = !family
            ? 'Choose Linux or Windows to view Guest Prep options.'
            : family === 'Linux'
                ? 'Automatic Linux preparation requires QEMU Guest Agent and the supported boot preparation bundle.'
                : 'QEMU Guest Agent and drivers are mandatory for automatic migration.';
        updatePrepDependencies();
    }
    function updatePrepDependencies() {
        if (field('template-family').value === 'Linux') return;
        const input = name => document.getElementById('template-prep-' + name);
        const tools = input('UninstallVmwareTools'), agent = input('InstallGuestAgentAndDrivers');
        if (!tools || !agent) return;
        for (const name of ['RemoveVmciAfterFirstBoot', 'RemoveUnwantedHardware']) {
            input(name).disabled = !tools.checked;
            if (!tools.checked) input(name).checked = false;
        }
        // Every automatic template requires installed guest software, even
        // when no optional first-boot actions were selected.
        agent.checked = true;
        agent.disabled = true;
    }
    function update() {
        const automatic = field('template-mode').value === 'Automatic', family = field('template-family').value;
        field('template-automatic').hidden = !automatic;
        const convertsDisks = field('include-DiskMode').checked && field('value-DiskMode').value !== '0';
        for (const [name, , type] of definitions) {
            const row = form.querySelector('[data-setting="' + name + '"]');
            const check = field('include-' + name), value = field('value-' + name);
            const manualOnly = ['PrepareVirtio', 'ScsiController', 'DiskBus', 'TargetNicModel'].includes(name);
            row.hidden = (automatic && manualOnly) || (name === 'UnmapSourceVmdks' && convertsDisks);
            check.disabled = row.hidden;
            value.disabled = row.hidden || !check.checked;
            value.required = !value.disabled && type !== 'text';
        }
        applyManualHardwareLocks(automatic);
        syncIsoControls();
        const credentials = automatic;
        field('template-credentials').hidden = !credentials;
        field('template-linux-credential-help').hidden = !credentials || family !== 'Linux';
        field('template-user').disabled = !credentials; field('template-user').required = credentials;
        field('template-password').disabled = !credentials;
        field('template-password').required = credentials && !(data.HasSavedCredentials &&
            field('template-user').value === plan.GuestUsername && family === plan.GuestFamily);
        renderPrep();
        updatePrepDependencies();
        if (!automatic && !isoLookupStarted) void loadIsos();
    }
    for (const id of ['template-family', 'template-mode', 'template-user'])
        field(id).addEventListener(id === 'template-user' ? 'input' : 'change', update);
    update();
    form.addEventListener('submit', async event => {
        event.preventDefault();
        const button = field('save-template');
        if (!button || button.disabled || !form.reportValidity()) return;
        const automatic = field('template-mode').value === 'Automatic';
        const options = { DefaultNicMacMode: field('template-mac-mode').value };
        for (const [name, , type] of definitions) {
            const check = field('include-' + name), input = field('value-' + name);
            if (!check.checked || input.disabled) continue;
            options[name] = type === 'boolean' ? input.value === 'true' :
                type === 'number' || name === 'DiskMode' ? Number(input.value) : input.value;
        }
        if (includeTags.checked) {
            try { options.ProxmoxTags = vmTags.value(); }
            catch (error) {
                field('template-error').textContent = error.message;
                field('template-error').hidden = false;
                return;
            }
        }
        if (!automatic && isoSelect.value !== keepIso) {
            const selected = isoSelect.value;
            if (selected && !availableIsos.has(selected)) {
                field('template-error').textContent = isoLookupPending
                    ? 'Wait for the ISO lookup to finish or choose Keep current ISO setting.'
                    : 'Choose an available ISO from the lookup, keep the VM setting, or do not mount.';
                field('template-error').hidden = false;
                return;
            }
            options.MountVirtioIso = selected !== '';
            options.VirtioIsoName = selected;
        }
        if (automatic) {
            const visible = Array.from(field('template-prep').querySelectorAll('input:checked')).map(x => x.value);
            if (!visible.includes('InstallGuestAgentAndDrivers')) {
                field('template-error').textContent = 'Install QEMU Guest Agent and drivers is required for Automatic templates.';
                field('template-error').hidden = false;
                return;
            }
            // Preserve signed operation IDs in canonical Windows order. Both
            // hidden steps remain internal: VirtIO SCSI before guest software,
            // and VMCI disable whenever VMware Tools uninstall is selected.
            const selected = new Set(visible);
            if (selected.has('UninstallVmwareTools')) selected.add('RemoveVmci');
            selected.add('InjectVirtioScsi');
            const order = field('template-family').value === 'Linux'
                ? ['InjectVirtioScsi', 'InstallGuestAgentAndDrivers', 'PreserveIpAddresses', 'EnableHa']
                : ['InjectVirtioScsi', 'OnlineDisks', 'InstallGuestAgentAndDrivers',
                    'UninstallVmwareTools', 'PreserveIpAddresses', 'RemoveUnwantedHardware',
                    'RemoveVmci', 'RemoveVmciAfterFirstBoot', 'EnableHa'];
            options.GuestPrepOperations = order.filter(operation => selected.has(operation));
        }
        const useCredentials = automatic;
        const request = {
            Plan: { Name: field('template-name').value.trim(), Version: plan.Version, StorageIdentifier: '',
                GuestFamily: field('template-family').value, MigrationMode: field('template-mode').value,
                Options: options, UseSavedCredentials: useCredentials,
                GuestUsername: useCredentials ? field('template-user').value.trim() : null },
            Password: useCredentials ? field('template-password').value : null,
            KeepSavedPassword: useCredentials && data.HasSavedCredentials && !field('template-password').value
        };
        field('template-error').hidden = true; button.disabled = true; button.textContent = 'Saving…';
        savePending = true; syncIsoControls();
        includeTags.disabled = true;
        catalogTarget.disabled = true;
        vmTags.setDisabled(true);
        try {
            const response = await fetch(form.dataset.saveUrl, {
                method: 'POST', credentials: 'same-origin', redirect: 'error',
                headers: { 'Content-Type': 'application/json', Accept: 'application/json',
                    RequestVerificationToken: form.querySelector('[name="__RequestVerificationToken"]').value },
                body: JSON.stringify(request)
            });
            const result = await response.json().catch(() => null);
            if (!response.ok) throw new Error(result?.error || (response.status === 409
                ? 'A newer version was saved. Reload before saving again.' : 'Could not save the template. Check your sign-in and selected settings.'));
            field('template-password').value = '';
            window.BareProxDirtyGuard?.clear(form);
            const location = response.headers.get('Location');
            if (!location) throw new Error('Saved. Return to the template list to view it.');
            const target = new URL(location, window.location.href);
            if (target.origin !== window.location.origin) throw new Error('Saved. Return to the template list to view it.');
            window.location.assign(target.href);
        } catch (error) {
            field('template-error').textContent = error.message || 'Could not save the template.';
            field('template-error').hidden = false;
        } finally {
            savePending = false; syncIsoControls(); button.disabled = false; button.textContent = 'Save template';
            includeTags.disabled = false;
            catalogTarget.disabled = false;
            vmTags.setDisabled(!includeTags.checked);
        }
    });
})();
