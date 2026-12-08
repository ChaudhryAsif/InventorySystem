// SuperAdmin popup on the gate pass lists: shows passes missing from accounts and posts the ticked ones.
document.addEventListener('DOMContentLoaded', () => {
    const byId = id => document.getElementById(id), esc = window.escapeHtml;
    const modal = byId('gpPostModal'), rows = byId('gpPostRows'), run = byId('gpPostRun'), all = byId('gpPostAll'), from = byId('gpPostFrom');
    if (!modal) return;
    const direction = document.getElementById('gatePassApp').dataset.direction;
    let passes = [], version = 0, busy = false;
    const money = n => Number(n).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const ticked = () => [...rows.querySelectorAll('input[data-id]:checked')].map(box => Number(box.dataset.id));
    const message = text => { rows.innerHTML = `<tr><td colspan="6">${esc(text)}</td></tr>`; };

    async function request(url, options) {
        const response = await fetch(url, { ...options, headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest', ...options?.headers } });
        const value = await response.json().catch(() => null);
        if (!response.ok || !value || value.success === false) throw new Error(value?.message || (response.status === 403 ? 'Only a SuperAdmin can do this.' : 'The request could not be completed. Please refresh and try again.'));
        return value;
    }
    function summary() {
        const ids = ticked(), total = passes.filter(p => ids.includes(p.id)).reduce((sum, p) => sum + p.amount, 0);
        byId('gpPostSummary').textContent = passes.length ? `${passes.length} not in accounts · ${ids.length} selected · ${money(total)}` : '';
        run.disabled = busy || !ids.length;
    }
    async function load() {
        const current = ++version;
        passes = []; all.checked = false; all.disabled = true; summary();
        if (!from.value) return message('Choose the starting date.');
        message('Loading…');
        try {
            const data = await request('/GatePass/MissingFromAccounts?direction=' + direction + '&from=' + from.value);
            if (current !== version) return;
            passes = data.passes;
            if (!passes.length) message('Every ' + direction + ' gate pass from this date is in accounts.');
            else rows.innerHTML = passes.map(p => `<tr class="${p.status}"><td><input type="checkbox" data-id="${p.id}" aria-label="Select ${esc(p.passNumber)}"${p.status === 'blocked' ? ' disabled' : ''}></td><td><a href="/GatePass/Create?direction=${direction}&id=${p.id}" target="_blank" rel="noopener">${esc(p.passNumber)}</a></td><td>${p.passDate}</td><td>${esc(p.party)}</td><td>${money(p.amount)}</td><td>${esc(p.note)}</td></tr>`).join('');
            all.disabled = !passes.some(p => p.status === 'ready');
        } catch (e) { if (current === version) message(e.message); }
        summary();
    }
    byId('gpPostOpen').onclick = () => { modal.hidden = false; load(); };
    byId('gpPostClose').onclick = () => { if (!busy) modal.hidden = true; };
    from.onchange = load;
    // "Select all" takes only the ready ones; passes that need a look are ticked one by one.
    all.onchange = () => { passes.filter(p => p.status === 'ready').forEach(p => rows.querySelector(`input[data-id="${p.id}"]`).checked = all.checked); summary(); };
    rows.addEventListener('change', summary);
    run.onclick = async () => {
        const ids = ticked();
        if (!ids.length || busy) return;
        const warned = passes.filter(p => ids.includes(p.id) && p.status === 'check').length;
        if (!await confirmDialog(`Post ${ids.length} gate pass(es) to accounts?` + (warned ? ` ${warned} of them has a warning in the Note column.` : ''), { title: 'Post to accounts' })) return;
        busy = true; run.disabled = true; run.textContent = 'Posting…';
        try {
            const result = await request('/GatePass/PostToAccounts', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ from: from.value, direction, ids }) });
            await alertDialog(result.message, { type: 'success' });
        } catch (e) { await alertDialog(e.message, { type: 'error' }); }
        busy = false; run.textContent = 'Post selected';
        load();
    };
});
