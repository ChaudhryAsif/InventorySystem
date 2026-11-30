// "Create item" from inside any item picker, so nobody has to leave the screen they are filling in.
//   ItemQuickCreate.open({name, groupId, groupType, lockGroup, unit, lockUnit}) -> Promise of the new item, or null if cancelled
//   ItemQuickCreate.attach({modal, bar, input, empty, context, onCreated})        -> adds the buttons to an item pop-up
// It saves through /Item/QuickCreate (same rules as the Items page). Only users who may create items (Item.Create) see it.
(function () {
    const can = () => document.body?.dataset.canCreateItem === 'true';
    const csrf = () => document.querySelector('meta[name="csrf-token"]')?.content || '';
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const UNITS = [['kg', 'KG'], ['pcs', 'PCS'], ['in', 'Inches']];
    const TYPE_LABEL = { RawMaterial: 'Raw Material', FinishedGoods: 'Finished Goods' };

    async function loadGroups(type) {
        const response = await fetch('/Item/GetQuickCreateOptions' + (type ? '?type=' + encodeURIComponent(type) : ''), { headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest' } });
        const data = await response.json().catch(() => null);
        if (!response.ok || !data?.success) throw new Error(data?.message || 'The item groups could not be loaded.');
        return data.groups;
    }

    function open(options = {}) {
        return new Promise(resolve => {
            const previous = document.activeElement;
            const backdrop = document.createElement('div'); backdrop.className = 'iqc-backdrop';
            backdrop.innerHTML = `<div class="iqc-box" role="dialog" aria-modal="true" aria-labelledby="iqcTitle">
                <header><h3 id="iqcTitle">Create item</h3><p>The new item is saved now and selected for you. Other details can be added later on the Items page.</p></header>
                <form class="iqc-form" novalidate>
                    <div class="iqc-error" role="alert" hidden></div>
                    <div class="iqc-field"><label for="iqcName">Item name *</label><input id="iqcName" maxlength="200" autocomplete="off" required /></div>
                    <div class="iqc-field"><label for="iqcGroup">Item group *</label><select id="iqcGroup" required><option value="">Loading groups...</option></select><span class="iqc-hint" id="iqcGroupHint"></span></div>
                    <div class="iqc-row">
                        <div class="iqc-field"><label for="iqcUnit">Unit *</label><select id="iqcUnit">${UNITS.map(([v, t]) => `<option value="${v}">${t}</option>`).join('')}</select></div>
                        <div class="iqc-field"><label for="iqcPrice">Sale price</label><input id="iqcPrice" type="number" min="0" step="0.01" placeholder="0" /></div>
                    </div>
                    <div class="iqc-field"><label for="iqcReorder">Reorder level</label><input id="iqcReorder" type="number" min="0" step="any" value="0" /></div>
                    <div class="iqc-actions"><button type="button" class="iqc-btn secondary" data-cancel>Cancel</button><button type="submit" class="iqc-btn" data-save>Create item</button></div>
                </form></div>`;
            document.body.append(backdrop);
            const $ = id => backdrop.querySelector('#' + id), form = backdrop.querySelector('form'), error = backdrop.querySelector('.iqc-error');
            const group = $('iqcGroup'), unit = $('iqcUnit'), save = backdrop.querySelector('[data-save]');
            $('iqcName').value = options.name || '';
            if (options.unit) { unit.value = options.unit; unit.disabled = !!options.lockUnit; }
            save.disabled = true;   // until the groups have loaded
            // Unit follows the group (finished goods count in PCS, raw materials weigh in KG) until the person picks one themselves.
            let unitTouched = false; unit.addEventListener('change', () => { unitTouched = true; });
            const defaultUnit = () => { if (unit.disabled || unitTouched || options.unit) return; unit.value = group.selectedOptions[0]?.dataset.type === 'RawMaterial' ? 'kg' : 'pcs'; };
            group.addEventListener('change', defaultUnit);
            const showError = message => { error.textContent = message; error.hidden = !message; };
            const finish = value => { backdrop.remove(); document.removeEventListener('keydown', onKey, true); previous?.focus?.(); resolve(value); };
            const onKey = e => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); finish(null); } };
            document.addEventListener('keydown', onKey, true);
            backdrop.querySelector('[data-cancel]').onclick = () => finish(null);

            // The group list: an existing group only (new groups are made on the Item Groups page).
            let groups = [];
            loadGroups(options.groupType).then(list => {
                groups = list;
                group.innerHTML = '<option value="">Choose a group...</option>' + groups.map(g => `<option value="${g.id}" data-type="${g.type}">${esc(g.name)} (${TYPE_LABEL[g.type] || g.type})</option>`).join('');
                if (options.groupId && groups.some(g => String(g.id) === String(options.groupId))) group.value = String(options.groupId);
                group.disabled = !!(options.lockGroup && group.value); defaultUnit();
                if (groups.length === 0) { showError('There is no item group of this type yet. Create the group on the Item Groups page first.'); save.disabled = true; } else save.disabled = false;
                $('iqcGroupHint').textContent = group.disabled ? 'The group is fixed for this screen.' : '';
                (options.name ? $('iqcPrice') : $('iqcName')).focus();
            }).catch(e => { group.innerHTML = '<option value="">Unavailable</option>'; showError(e.message); save.disabled = true; });
            setTimeout(() => $('iqcName').focus(), 30);

            form.addEventListener('submit', async e => {
                e.preventDefault(); showError('');
                const name = $('iqcName').value.trim();
                if (!name) { showError('Enter the item name.'); $('iqcName').focus(); return; }
                if (!group.value) { showError('Choose an item group.'); group.focus(); return; }
                save.disabled = true; const label = save.textContent; save.textContent = 'Creating...';
                try {
                    const response = await fetch('/Item/QuickCreate', {
                        method: 'POST', headers: { 'Content-Type': 'application/json', Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest', 'X-CSRF-TOKEN': csrf() },
                        body: JSON.stringify({ name, categoryId: Number(group.value), stockUnit: unit.value, salePrice: $('iqcPrice').value === '' ? null : Number($('iqcPrice').value), reorderLevel: $('iqcReorder').value === '' ? 0 : Number($('iqcReorder').value) })
                    });
                    const data = await response.json().catch(() => null);
                    if (response.status === 403) throw new Error('You do not have permission to create items.');
                    if (!response.ok || !data?.success) throw new Error(data?.message || 'The item could not be created. Please try again.');
                    finish(data.item);
                } catch (err) { showError(err.message); save.disabled = false; save.textContent = label; }
            });
        });
    }

    // Wait for a page's own list loader (some are not awaitable) until the new item shows up in its list.
    async function waitFor(check, ms = 8000) { const end = Date.now() + ms; while (Date.now() < end) { try { if (check()) return true; } catch { } await new Promise(r => setTimeout(r, 120)); } return false; }

    // Adds a "+ New item" button to an item pop-up (and a "Create ..." link in its empty message).
    //   modal: the pop-up element or selector, bar: selector of the search row, input: selector of the search box,
    //   empty: selector of the "no items" message (optional), context(): extra options for open(), onCreated(item): selects it
    function attach(config) {
        if (!can()) return null;
        const modal = typeof config.modal === 'string' ? document.querySelector(config.modal) : config.modal; if (!modal) return null;
        const bar = modal.querySelector(config.bar), input = config.input ? modal.querySelector(config.input) : null;
        async function start() {
            const extra = (await config.context?.()) || {};
            const item = await open({ name: (input?.value || '').trim(), ...extra });
            if (item) await config.onCreated(item);
        }
        if (bar) { const button = document.createElement('button'); button.type = 'button'; button.className = 'iqc-new'; button.textContent = '+ New item'; button.title = 'Create an item that is not in the list'; button.onclick = start; bar.append(button); }
        const empty = config.empty ? modal.querySelector(config.empty) : null;
        if (empty) { const link = document.createElement('button'); link.type = 'button'; link.className = 'iqc-link'; link.textContent = '+ Create the item'; link.onclick = start; empty.append(link); }
        return { start };
    }

    // The customer and supplier fields hold "group:12" for an item group (or a plain id for an ordinary party).
    function groupIdFrom(value) { const m = /^(?:group:)?(\d+)$/.exec(String(value ?? '').trim()); return m && String(value).startsWith('group:') ? Number(m[1]) : null; }

    window.ItemQuickCreate = { can, open, attach, waitFor, groupIdFrom };
})();
