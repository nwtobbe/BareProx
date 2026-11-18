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
    const validTag = /^[A-Za-z0-9_][A-Za-z0-9_.+\-]*$/;
    const maxLength = 4096;

    window.createMigrationVmTagPicker = (root, endpoint, { template = false, onRender = null } = {}) => {
        root.innerHTML = `
            <fieldset>
                <legend class="form-label fs-6">Proxmox tags</legend>
                <div class="d-flex flex-wrap gap-2 mb-2" data-selected-tags></div>
                <div class="row g-2" data-tag-entry>
                    <div class="col-sm-6" data-existing-tag-entry>
                        <select class="form-select" aria-label="Add an existing Proxmox tag"></select>
                    </div>
                    <div class="col-sm-6" data-new-tag-entry>
                        <div class="input-group">
                            <input type="text" class="form-control" placeholder="New tag" aria-label="New Proxmox tag" autocomplete="off" spellcheck="false">
                            <button class="btn btn-outline-secondary" type="button">Add tag</button>
                        </div>
                    </div>
                </div>
                <div class="d-flex align-items-center flex-wrap gap-2">
                    <div class="form-text" data-tag-catalog role="status"></div>
                    <button class="btn btn-sm btn-outline-secondary d-none" type="button" data-tag-retry>Retry</button>
                </div>
                <div class="form-text text-warning" data-tag-restricted role="status"></div>
                <button class="btn btn-sm btn-outline-secondary mt-2 d-none" type="button" data-discard-tag-draft>Discard unadded tag</button>
                <div class="form-text text-danger" data-tag-error role="status"></div>
            </fieldset>`;
        const controls = root.querySelector('fieldset');
        const choices = root.querySelector('select'), input = root.querySelector('input');
        const add = root.querySelector('button'), chips = root.querySelector('[data-selected-tags]');
        const catalog = root.querySelector('[data-tag-catalog]'), error = root.querySelector('[data-tag-error]');
        const retry = root.querySelector('[data-tag-retry]');
        const entry = root.querySelector('[data-tag-entry]');
        const existingEntry = root.querySelector('[data-existing-tag-entry]');
        const newEntry = root.querySelector('[data-new-tag-entry]');
        const restricted = root.querySelector('[data-tag-restricted]');
        const discardDraft = root.querySelector('[data-discard-tag-draft]');
        let selected = [], available = [], request, policy = null;
        const canonical = tag => policy && !template && !policy.caseSensitive ? tag.toLowerCase() : tag;
        const canCreate = () => policy?.mode === 'free' && policy.canCreate === true;
        const canChoose = () => policy != null && policy.mode !== 'none';
        const policyKey = tag => policy?.caseSensitive === false ? tag.toLowerCase() : tag;
        const permitted = tag => canChoose() &&
            !policy.registeredTags.some(t => policyKey(t) === policyKey(tag)) &&
            (canCreate() || available.some(t => policyKey(t) === policyKey(tag)));
        function styleChip(chip, tag) {
            if (!policy) return;
            const label = policy.caseSensitive ? tag : tag.toLowerCase();
            const color = policy.colors?.[label];
            // Match the PVE widget-toolkit tag color convention: a 31-based
            // 32-bit hash of the tag plus "prox", low byte first, blended
            // with 30% white. Explicit datacenter overrides take precedence.
            const hash = Array.from(label + 'prox').reduce((n, c) =>
                (Math.imul(n, 31) + c.charCodeAt(0)) | 0, 0);
            const rgb = /^#[0-9a-f]{6}$/i.test(color?.background || '')
                ? color.background.slice(1).match(/../g).map(x => parseInt(x, 16))
                : [0, 8, 16].map(shift => ((hash >>> shift) & 255) * 0.7 + 76.5);
            const background = 'rgb(' + rgb.join(', ') + ')';
            chip.style.backgroundColor = background;
            chip.style.borderColor = background;
            // PVE-style light/dark contrast, unless an explicit text color is set.
            const weights = [0.2126729, 0.7151522, 0.072175];
            let luminance = rgb.reduce((sum, channel, i) =>
                sum + weights[i] * (channel / 255) ** 2.4, 0);
            if (luminance <= 0.022) luminance += (0.022 - luminance) ** 1.414;
            const whiteContrast = 1 - luminance ** 0.65;
            const blackContrast = luminance ** 0.56 - 0.046134502;
            chip.style.color = /^#[0-9a-f]{6}$/i.test(color?.foreground || '')
                ? color.foreground : whiteContrast >= Math.abs(blackContrast) ? '#ffffff' : '#000000';
        }
        input.maxLength = maxLength;

        function render() {
            chips.replaceChildren();
            const shown = policy?.alphabetical && !template ? [...selected].sort() : selected;
            for (const tag of shown) {
                const chip = document.createElement('button');
                chip.className = 'btn btn-sm btn-outline-secondary text-break text-start';
                chip.type = 'button';
                chip.textContent = tag + ' ×';
                styleChip(chip, tag);
                if (policy && !permitted(tag)) {
                    chip.classList.add('border-danger');
                    chip.title = 'Not allowed by the destination cluster';
                }
                chip.setAttribute('aria-label', 'Remove tag ' + tag);
                chip.addEventListener('click', () => {
                    selected = selected.filter(value => value !== tag);
                    error.textContent = '';
                    render();
                    if (canCreate()) input.focus();
                    else if (!choices.disabled) choices.focus();
                });
                chips.append(chip);
            }

            const remaining = available.filter(tag => permitted(tag) && !selected.some(t => policyKey(t) === policyKey(tag)));
            choices.replaceChildren(new Option(remaining.length ? 'Add an existing tag' : 'No existing tags available', ''));
            for (const tag of remaining) choices.add(new Option(tag, tag));
            const choose = canChoose(), create = canCreate();
            const hiddenDraft = !create && !!input.value.trim();
            const hasSelections = selected.length > 0;
            // Hide the entire section when the cluster prohibits tags, except
            // when saved/template tags or a draft need explicit removal.
            // Never silently discard tags or hide the controls needed to fix
            // an invalid queued/template selection.
            if (!template)
                root.hidden = policy?.mode === 'none' && !hasSelections && !hiddenDraft;
            entry.classList.toggle('d-none', !choose && !create);
            existingEntry.classList.toggle('d-none', !choose);
            existingEntry.classList.toggle('col-sm-6', create);
            existingEntry.classList.toggle('col-12', !create);
            newEntry.classList.toggle('d-none', !create);
            choices.disabled = !choose || remaining.length === 0;
            input.disabled = add.disabled = !create;
            discardDraft.classList.toggle('d-none', !hiddenDraft);
            restricted.textContent = policy?.mode === 'none' && (hasSelections || hiddenDraft)
                ? (template ? 'Tags are disabled on this catalog destination. Saved tags can be kept for other destinations.'
                    : 'Tags are disabled on this destination. Migration can continue; selected tags will be skipped if this policy remains.')
                : hiddenDraft ? 'New tags are not allowed by the destination policy. Discard the unadded tag or review it before saving.'
                : policy && selected.some(tag => !permitted(tag))
                    ? (template ? 'Some saved tags are not allowed on this catalog destination; they will be checked against the actual migration destination.'
                        : 'Some selected tags are not allowed on this destination. Migration can continue with a warning.') : '';
            onRender?.({ mode: policy?.mode ?? null, hasSelections, hasDraft: !!input.value.trim() });
        }

        function including(tag) {
            if (!tag) return selected;
            if (!validTag.test(tag))
                throw new Error('Start a tag with a letter, digit or underscore. Use only letters, digits, underscores, hyphens, plus signs or dots.');
            tag = canonical(tag);
            if (!permitted(tag)) throw new Error('This tag is not allowed by the destination Proxmox cluster.');
            const current = [...new Set(selected.map(canonical))];
            const tags = current.includes(tag) ? current : [...current, tag];
            if (tags.join(';').length > maxLength)
                throw new Error('Proxmox tags exceed 4096 characters.');
            return tags;
        }

        function addTag(tag) {
            try {
                selected = including(tag);
                input.value = '';
                error.textContent = '';
                render();
            } catch (problem) { error.textContent = problem.message; }
        }

        choices.addEventListener('change', () => { if (choices.value) addTag(choices.value); });
        add.addEventListener('click', () => { if (canCreate()) addTag(input.value.trim()); });
        discardDraft.addEventListener('click', () => {
            input.value = '';
            error.textContent = '';
            render();
        });
        input.addEventListener('input', () => { error.textContent = ''; });
        input.addEventListener('keydown', event => {
            if (event.key !== 'Enter') return;
            event.preventDefault();
            if (canCreate()) addTag(input.value.trim());
        });

        function clearLookup() {
            request?.abort();
            request = null;
            available = [];
            policy = null;
            catalog.textContent = '';
            retry.classList.add('d-none');
            retry.onclick = null;
            render();
        }

        async function load(selectionId) {
            clearLookup();
            const controller = new AbortController();
            request = controller;
            catalog.textContent = 'Loading Proxmox tags…';
            try {
                const url = new URL(endpoint, window.location.href);
                if (selectionId != null) url.searchParams.set(template ? 'clusterId' : 'selectionId', selectionId);
                const response = await fetch(url, {
                    credentials: 'same-origin', cache: 'no-store', redirect: 'error',
                    signal: AbortSignal.any([controller.signal, AbortSignal.timeout(15000)])
                });
                if (!response.ok) throw new Error('Tag lookup failed.');
                const data = await response.json();
                if (request !== controller) return;
                if (!Array.isArray(data.tags) || !Array.isArray(data.registeredTags) ||
                    typeof data.canCreate !== 'boolean' || typeof data.caseSensitive !== 'boolean')
                    throw new Error('Invalid tag policy.');
                policy = data;
                available = [...new Set(data.tags.filter(tag => typeof tag === 'string' && validTag.test(tag)))];
                if (!template) selected = [...new Set(selected.map(canonical))];
                catalog.textContent = 'Tag access: ' + data.mode +
                    (canCreate() ? ' (new tags allowed)' : data.mode === 'none' ? ' (tags disabled)' : ' (choose allowed tags only)') +
                    (template ? '. Actual migration destinations are checked again when queued.' : '');
                render();
            } catch (_) {
                if (request === controller) {
                    catalog.textContent = template ? 'Tag catalog unavailable. Retry to select tags; saved tags are checked against the actual destination when queued.' :
                        'Tag policy could not be loaded. Retry or continue with a warning for requested tags.';
                    retry.onclick = () => void load(selectionId);
                    retry.classList.remove('d-none');
                    render();
                }
            } finally { if (request === controller) request = null; }
        }

        function setValue(value) {
            selected = typeof value === 'string' ? [...new Set(value.split(';').map(tag => tag.trim()).filter(Boolean))] : [];
            input.value = '';
            error.textContent = '';
            render();
        }

        render();
        return {
            clearLookup, load, setValue,
            // Migration admission handles invalid or unavailable tags as warnings.
            // Keep the strict value() for saving reusable template definitions.
            requestedValue: () => [...new Set([...selected, input.value.trim()].filter(Boolean))].join(';'),
            value: () => {
                if (!canCreate() && input.value.trim())
                    throw new Error('Discard the unadded tag: new tags are not allowed by the destination policy.');
                const tags = [...new Set(including(input.value.trim()).map(canonical))];
                // Templates are reusable: preserve previously saved, syntactically
                // valid tags when browsing a different or unavailable catalog.
                // New additions and drafts still require the selected policy.
                if (tags.some(tag => !validTag.test(tag) || (!template && !permitted(tag))))
                    throw new Error('One or more tags are not allowed by the destination Proxmox cluster, or its policy is unavailable.');
                if (!template && policy?.alphabetical) tags.sort();
                return tags.join(';');
            },
            setDisabled: disabled => {
                controls.disabled = disabled;
                choices.disabled = !canChoose() || choices.options.length <= 1;
            },
            snapshot: () => ({ tags: selected.join(';'), draft: input.value }),
            restore: state => { setValue(state.tags); input.value = state.draft; render(); }
        };
    };
})();
