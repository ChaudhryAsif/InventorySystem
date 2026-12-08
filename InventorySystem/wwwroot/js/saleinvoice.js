// ── Sale Invoice column map ─────────────────────────────────────────────────
//  cells[0]  #
//  cells[1]  Item ID input + 🔍 lookup button
//  cells[2]  Item Name (readonly)
//  cells[3]  Quantity                              data-field="qty"
//  cells[4]  Sale Price                            data-field="price"
//  cells[5]  Disc %                                data-field="disc"
//  cells[6]  Disc Amt (readonly, calculated)
//  cells[7]  Total    (readonly, calculated)
//  cells[8]  Remove button
// ───────────────────────────────────────────────────────────────────────────

// Self-contained placeholder — via.placeholder.com is no longer online, so items
// without a real photo must fall back to something that doesn't depend on the network.
const NO_IMAGE_PLACEHOLDER = "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='100' height='100'%3E%3Crect width='100' height='100' fill='%23e2e8f0'/%3E%3Ccircle cx='38' cy='36' r='8' fill='%23ffffff'/%3E%3Cpath d='M20 78 L42 50 L58 68 L72 48 L90 78 Z' fill='%23ffffff'/%3E%3C/svg%3E";

let rowCounter    = 0;
let selectedCustomer = null;
let customerGroupId=null,itemLookupVersion=0;
let allCustomers  = [];
let selectedItem  = null;
let allItems      = [];
let currentRow    = null;
let editId        = null;   // set when editing an existing invoice (?id=)
// Production orders can no longer be chosen here; an old invoice made from one keeps its link when saved.
let savedProductionOrderId = null;
let gatePasses = [];
// Gate passes on this invoice ({id, number}); any number of passes can be added.
let linkedPasses = [];
const gatePassMode = () => linkedPasses.length > 0;
const passNumbers = () => linkedPasses.map(p => p.number).join(', ');
// Outward is a normal sale. Inward is for suppliers and others named on Inward gate passes; it changes no stock or accounts.
const typeInputs = () => [...document.querySelectorAll('input[name="invoiceType"]')];
const invoiceType = () => typeInputs().find(i => i.checked)?.value || 'Outward';
const inward = () => invoiceType() === 'Inward';
const partyWord = () => inward() ? 'party' : 'customer';
const typeQuery = () => '&invoiceType=' + invoiceType();

// Words on the screen follow the chosen type.
function applyInvoiceType() {
    const set = (id, text) => { const el = document.getElementById(id); if (el) el.textContent = text; };
    set('partyLabel', inward() ? 'Party' : 'Customer Account');
    set('partyDetailsLabel', inward() ? 'Party Details' : 'Customer Details');
    set('priceHeader', inward() ? 'Purchase Price' : 'Sale Price');
    set('popupPriceHeader', inward() ? 'Purchase Price' : 'Sale Price');
    set('customerModalTitle', inward() ? 'Select Party' : 'Select Customer');
    set('selectCustomerBtn', inward() ? '✓ Select Party' : '✓ Select Customer');
    document.getElementById('customerAccount').placeholder = 'Search ' + partyWord() + '...';
    document.getElementById('customerDetails').placeholder = (inward() ? 'Party' : 'Customer') + ' details...';
    document.getElementById('customerSearchInput').placeholder = '🔍 Search by name or phone...';
    document.getElementById('customerGroupFilter').hidden = inward();
}

function setInvoiceType(type, locked) {
    typeInputs().forEach(i => { i.checked = i.value === type; i.disabled = locked; });
    applyInvoiceType();
}

function clearPartyAndItems() {
    for (const id of ['customerAccount', 'hftxtCustomerId', 'customerDetails', 'refNo']) document.getElementById(id).value = '';
    selectedCustomer = null; customerGroupId = null; linkedPasses = []; allItems = []; allCustomers = []; itemLookupVersion++;
    document.getElementById('customerGroupFilter').value = '';
    document.getElementById('itemsBody').replaceChildren(); rowCounter = 0; addNewRow();
    showGatePassBox('');
    calculateTotals();
}

async function onInvoiceTypeChange() {
    const chosen = invoiceType();
    const used = document.getElementById('hftxtCustomerId').value || [...document.querySelectorAll('#itemsBody tr')].some(r => r.cells[1].querySelector('input').value || r.dataset.fromPass);
    if (used && !await confirmDialog('Change to ' + chosen + '? The ' + (chosen === 'Inward' ? 'customer' : 'party') + ' and items on this invoice will be cleared.')) {
        setInvoiceType(chosen === 'Inward' ? 'Outward' : 'Inward', false);
        return;
    }
    clearPartyAndItems();
    applyInvoiceType();
}
document.querySelectorAll('input[name="invoiceType"]').forEach(i => i.addEventListener('change', onInvoiceTypeChange));

// ── Init ────────────────────────────────────────────────────────────────────
window.addEventListener('DOMContentLoaded', async function () {
    const id = new URLSearchParams(window.location.search).get('id');
    if (id) {
        editId = parseInt(id);
        await loadInvoiceForEdit(editId);
        showGatePassBox(gatePassMode() ? 'Made from gate pass ' + passNumbers() + '.' : '');
    } else {
        applyInvoiceType();
        addNewRow();
        loadNextInvoiceNumber();
    }
});

// ── Load an existing invoice into the form (edit mode) ───────────────────────
async function loadInvoiceForEdit(id) {
    try {
        const res = await fetch('/Sale/GetSaleById?id=' + id);
        if (!res.ok) { await alertDialog('Invoice not found.', { type: 'error' }); window.location.href = '/Sale/List'; return; }
        const inv = await res.json();
        savedProductionOrderId = inv.productionOrderId || null;
        linkedPasses = (inv.gatePasses || []).map(p => ({ id: p.id, number: p.number }));
        // A saved invoice keeps its type.
        setInvoiceType(inv.isInward ? 'Inward' : 'Outward', true);

        const header = document.querySelector('.page-header h2');
        if (header) header.textContent = '✏️ Edit ' + (inv.isInward ? 'Inward' : 'Sale') + ' Invoice #' + inv.saleId;

        document.getElementById('invoiceNo').value   = inv.saleId;
        document.getElementById('refNo').value        = inv.refNo || '';
        if (inv.saleDate) document.getElementById('invoiceDate').value = inv.saleDate;
        if (document.getElementById("posBranch")) document.getElementById("posBranch").value = inv.branchID || 1;
        document.getElementById('paymentMode').value  = (inv.paymentMode ?? 0).toString();
        document.getElementById('paymentModeGroup').hidden = false;

        document.getElementById('hftxtCustomerId').value = inv.customerID || '';
        customerGroupId=inv.customerGroupId??null;
        document.getElementById('customerAccount').value = inv.customerName || '';
        document.getElementById('customerDetails').value = '';
        document.getElementById('remarks').value         = inv.remarks || '';

        document.getElementById('gstPercent').value  = inv.gstPer || 0;
        document.getElementById('freight').value     = inv.freightExp || 0;
        document.getElementById('otherExp').value    = inv.otherExp || 0;
        const total = parseFloat(inv.totalAmount) || 0;
        const discPct = total > 0 ? ((parseFloat(inv.discount) || 0) / total) * 100 : 0;
        document.getElementById('discPercent').value = discPct.toFixed(2);

        // Rebuild item rows
        document.getElementById('itemsBody').innerHTML = '';
        rowCounter = 0;
        (inv.items || []).forEach(it => {
            addNewRow();
            const row = document.querySelector('#itemsBody tr:last-child');
            row.cells[1].querySelector('input').value = it.itemId;
            row.cells[2].querySelector('input').value = it.descr || '';
            const qtyInput = row.cells[3].querySelector('input');
            qtyInput.value = it.quantity;
            row.cells[4].querySelector('input').value = parseFloat(it.salePrice || 0).toFixed(2);
            row.cells[5].querySelector('input').value = it.discPer || 0;
            setSaleUnit(row,it.stockUnit);
            if (gatePassMode()) { row.dataset.fromPass = '1'; row.dataset.passes = linkedPasses.map(p => p.id).join(' '); }
            calculateRowTotal(row);
        });
        if ((inv.items || []).length === 0) addNewRow();

        calculateTotals();
    } catch (e) {
        console.error(e);
        await alertDialog('Error loading invoice for edit.', { type: 'error' });
        window.location.href = '/Sale/List';
    }
}

// ── Row management ──────────────────────────────────────────────────────────
document.getElementById('addRowBtn').addEventListener('click', addNewRow);

function addNewRow() {
    rowCounter++;
    const tbody = document.getElementById('itemsBody');
    const newRow = document.createElement('tr');

    newRow.innerHTML = `
        <td>${rowCounter}</td>
        <td>
            <div style="display: flex; align-items: center; gap: 0.3rem;">
                <input type="hidden" class="table-input" placeholder="ID" readonly style="flex: 1;">
                <button type="button" class="item-lookup-icon" onclick="openItemLookup(this)">🔍</button>
            </div>
        </td>
        <td><input type="text" class="table-input" placeholder="Enter item name" readonly></td>
        <td><input type="number" class="table-input" value="0" min="0" step="0.01" data-field="qty"></td>
        <td><input type="number" class="table-input" value="0" step="0.01" data-field="price"></td>
        <td><input type="number" class="table-input highlight" value="0" min="0" max="100" data-field="disc"></td>
        <td><input type="number" class="table-input" value="0" readonly></td>
        <td><input type="number" class="table-input" value="0" readonly></td>
        <td><button type="button" class="btn-remove">×</button></td>
    `;

    tbody.appendChild(newRow);
    const unit=document.createElement("small");unit.className="sale-unit";newRow.cells[3].append(unit);

    newRow.querySelectorAll('input[data-field]').forEach(input => {
        input.addEventListener('input', function () {
            calculateRowTotal(newRow);
        });
    });

    newRow.querySelector('.btn-remove').addEventListener('click', function () {
        removeRow(newRow);
    });
}

async function removeRow(row) {
    const only = document.getElementById('itemsBody').rows.length === 1;
    // The last row stays unless it carries a gate pass, which is removed with it.
    if (only && !row.dataset.passes) { await alertDialog('At least one row is required!', { type: 'warning' }); return; }
    if (!await confirmDialog('Remove this item?', { danger: true })) return;
    row.remove();
    if (only) addNewRow();
    dropUnusedPasses();
    updateRowNumbers();
    calculateTotals();
}

// A gate pass stays on the invoice only while at least one of its rows does.
function dropUnusedPasses() {
    const used = new Set([...document.querySelectorAll('#itemsBody tr')].flatMap(r => (r.dataset.passes || '').split(' ')));
    const gone = linkedPasses.filter(p => !used.has(String(p.id)));
    if (!gone.length) return;
    linkedPasses = linkedPasses.filter(p => used.has(String(p.id)));
    const ref = document.getElementById('refNo');
    if (gone.some(p => p.number === ref.value)) ref.value = linkedPasses[0]?.number || '';
    showGatePassBox(gatePassMode() ? 'Gate pass ' + passNumbers() + ' is on this invoice.' : '');
}

function updateRowNumbers() {
    const rows = document.querySelectorAll('#itemsBody tr');
    rows.forEach((row, index) => {
        row.cells[0].textContent = index + 1;
    });
    rowCounter = rows.length;
}

// ── Calculations ────────────────────────────────────────────────────────────
// ── Calculations ────────────────────────────────────────────────────────────
function calculateRowTotal(row) {
    const qtyInput = row.cells[3].querySelector('input');
    const qty = parseFloat(qtyInput.value) || 0;

    const price = parseFloat(row.cells[4].querySelector('input').value) || 0;
    const discPct = parseFloat(row.cells[5].querySelector('input').value) || 0;

    const subtotal = qty * price;
    const discAmt = (subtotal * discPct) / 100;
    const total = subtotal - discAmt;

    row.cells[6].querySelector('input').value = discAmt.toFixed(2);
    row.cells[7].querySelector('input').value = total.toFixed(2);

    calculateTotals();
}

function calculateTotals() {
    const rows = document.querySelectorAll('#itemsBody tr');
    let totalQty = 0, invoiceTotal = 0;const quantities={};

    rows.forEach(row => {
        const q=Number(row.cells[3].querySelector('input').value)||0;totalQty+=q;if(row.dataset.unit)quantities[row.dataset.unit]=(quantities[row.dataset.unit]||0)+q;
        invoiceTotal += parseFloat(row.cells[7].querySelector('input').value) || 0;
    });

    const gstPct   = parseFloat(document.getElementById('gstPercent').value) || 0;
    const freight  = parseFloat(document.getElementById('freight').value)    || 0;
    const otherExp = parseFloat(document.getElementById('otherExp').value)   || 0;
    const discPct  = parseFloat(document.getElementById('discPercent').value) || 0;

    const gstAmt   = (invoiceTotal * gstPct)  / 100;
    const discAmt  = (invoiceTotal * discPct) / 100;
    const netAmt   = invoiceTotal + gstAmt + freight + otherExp - discAmt;

    document.getElementById('totalQty').value        = Object.entries(quantities).map(([u,q])=>parseFloat(q.toFixed(3))+' '+u.toUpperCase()).join(' + ')||String(totalQty);
    document.getElementById('invoiceTotal').value    = invoiceTotal.toFixed(2);
    document.getElementById('gstAmount').value       = gstAmt.toFixed(2);
    document.getElementById('discAmount').value      = discAmt.toFixed(2);
    document.getElementById('netAmount').textContent = netAmt.toFixed(2);
}

document.getElementById('gstPercent').addEventListener('input', calculateTotals);
document.getElementById('freight').addEventListener('input',    calculateTotals);
document.getElementById('otherExp').addEventListener('input',   calculateTotals);
document.getElementById('discPercent').addEventListener('input', calculateTotals);

// ── Invoice number ──────────────────────────────────────────────────────────
function loadNextInvoiceNumber() {
    fetch('/Sale/GetNextInvoiceNumber')
        .then(res => res.json())
        .then(data => { document.getElementById('invoiceNo').value = data.invoiceNo; })
        .catch(err => console.error('Error fetching invoice number:', err));
}

// ── Reset form ──────────────────────────────────────────────────────────────
function resetForm() {
    if (window.posMarkSaved) window.posMarkSaved();
    editId = null;
    savedProductionOrderId = null;
    linkedPasses = [];
    document.getElementById('btnCustomerAccount').disabled = false;
    setInvoiceType(invoiceType(), false);
    showGatePassBox('');
    document.querySelector('#saleForm button[type="submit"]').disabled = false;
    const header = document.querySelector('.page-header h2');
    if (header) header.textContent = '🛒 Sale Invoice';
    document.getElementById('refNo').value           = '';
    document.getElementById('invoiceDate').value     = localDate();
    document.getElementById('customerAccount').value = '';
    document.getElementById('hftxtCustomerId').value = '';
    document.getElementById('customerDetails').value = '';
    document.getElementById('remarks').value         = '';
    document.getElementById('paymentMode').selectedIndex = 0;
    document.getElementById('paymentModeGroup').hidden = true;

    selectedCustomer = null;customerGroupId=null;itemLookupVersion++;

    document.getElementById('itemsBody').innerHTML = '';
    rowCounter = 0;
    addNewRow();

    document.getElementById('gstPercent').value  = '0';
    document.getElementById('freight').value     = '0';
    document.getElementById('otherExp').value    = '0';
    document.getElementById('discPercent').value = '0';
    document.getElementById('cashReceived').value = '';
    calculateTotals();
    updateCashChange();
    loadNextInvoiceNumber();
}

// Shows the linked gate passes above the form.
function showGatePassBox(text) {
    document.getElementById('gatePassBox').hidden = !gatePassMode();
    if (text !== undefined) document.getElementById('gatePassInfo').textContent = text;
}

// Status line inside the item popup: shows what was just added, so it is clear the popup keeps taking items.
function popupStatus(text) { const el = document.getElementById('itemPopupStatus'); if (el) el.textContent = text || ''; }

// Dropdown 1 of the item popup: the customer's open gate passes.
async function loadGatePassOptions(customer, version) {
    const select = document.getElementById('categoryFilter');
    select.replaceChildren(new Option('Gate pass (optional)', ''));
    gatePasses = [];
    try {
        const response = await fetch('/Sale/GetGatePasses?customer=' + encodeURIComponent(customer) + (editId ? '&saleId=' + editId : '') + typeQuery());
        const data = await response.json();
        if (version !== itemLookupVersion) return;
        // No permission to read gate passes: the dropdown stays empty.
        if (response.status === 403) return;
        if (!response.ok || !data.success) { select.add(new Option('Gate passes could not be loaded', '')); select.options[1].disabled = true; return; }
        gatePasses = data.passes || [];
        if (!gatePasses.length) { select.add(new Option('No ' + invoiceType() + ' gate pass for this ' + partyWord(), '')); select.options[1].disabled = true; return; }
        for (const p of gatePasses) select.add(new Option(p.passNumber + ' — ' + p.passDate + ' — ' + p.lines.length + ' item(s)' + (p.invoiceCount ? ' — invoiced ' + p.invoiceCount + 'x' : ''), p.id));
    } catch (error) { select.add(new Option('Gate passes could not be loaded', '')); select.options[1].disabled = true; }
}

// Picks wait in the popup table until Select Item; nothing reaches the invoice before that.
// One row per item: { item, line, pass, qty }; pass and line are set for rows that came from a gate pass.
let pickedRows = [];

// Picking a gate pass lists its items in the popup table, one row per item.
async function onGatePassPick() {
    const select = document.getElementById('categoryFilter');
    const pass = gatePasses.find(p => String(p.id) === select.value);
    select.value = '';
    if (!pass) return;
    // Adding the same pass twice would double its quantities, so only that case is refused.
    if (linkedPasses.some(p => p.id === pass.id)) { popupStatus('Gate pass ' + pass.passNumber + ' is already added to this invoice.'); return; }
    if (pickedRows.some(r => r.pass?.id === pass.id || r.periodPasses?.some(p => p.id === pass.id))) { popupStatus('Gate pass ' + pass.passNumber + ' is already in the list.'); return; }
    for (const line of pass.lines) pickedRows.push({ pass, line: { ...line }, qty: Number(line.quantity) });
    renderPicked();
    popupStatus('Gate pass ' + pass.passNumber + ': ' + pass.lines.length + ' item(s) listed. Remove any you do not want, add more items, then press Select Item.');
}

function renderPicked() {
    const body = document.getElementById('itemTableBody');
    body.replaceChildren();
    if (!pickedRows.length) {
        const tr = document.createElement('tr'); const td = document.createElement('td');
        td.colSpan = 5; td.style.cssText = 'text-align:center;padding:2rem;'; td.textContent = 'Nothing added yet. Choose a gate pass or an item above.';
        tr.appendChild(td); body.appendChild(tr);
    }
    for (const row of pickedRows) {
        const fromPass = !!row.pass;
        const name = fromPass ? (row.line.itemName || row.line.description || 'Item') + (row.line.itemId ? '' : ' (pick the item on the invoice)') : row.item.itemName;
        const price = fromPass ? Number(row.line.price || 0) : row.price ?? (Number(row.item.salePrice) || 0);
        const qty = document.createElement('input');
        qty.type = 'number'; qty.min = '0'; qty.step = (fromPass ? row.line.unit : row.item.stockUnit) === 'pcs' ? '1' : '0.001'; qty.value = row.qty; qty.className = 'picked-qty';
        qty.oninput = () => { row.qty = parseFloat(qty.value) || 0; };
        const remove = document.createElement('button');
        remove.type = 'button'; remove.className = 'picked-remove'; remove.textContent = '✖'; remove.title = 'Remove';
        remove.onclick = () => { pickedRows = pickedRows.filter(r => r !== row); renderPicked(); popupStatus(pickedRows.length ? pickedRows.length + ' item(s) in the list. Press Select Item when ready.' : ''); };
        const tr = document.createElement('tr');
        for (const c of [name, qty, price.toFixed(2), fromPass ? row.pass.passNumber : row.periodPasses ? 'Gate pass date range' : 'Added', remove]) {
            const td = document.createElement('td'); if (c instanceof Node) td.appendChild(c); else td.textContent = c; tr.appendChild(td);
        }
        body.appendChild(tr);
    }
    document.getElementById('selectItemBtn').disabled = !pickedRows.length;
}

function clearPicked() { pickedRows = []; renderPicked(); }

// Select Item: moves every row of the popup table onto the invoice.
async function confirmPicked() {
    if (!pickedRows.length) return;
    if (pickedRows.some(r => !(r.qty > 0))) { popupStatus('Enter a quantity above zero for every row, or remove the row.'); return; }
    // A gate pass is linked only through the rows still in the list.
    const byPass = new Map();
    for (const r of pickedRows.filter(r => r.pass)) {
        r.line.quantity = r.qty;
        if (!byPass.has(r.pass.id)) byPass.set(r.pass.id, { pass: r.pass, lines: [] });
        byPass.get(r.pass.id).lines.push(r.line);
    }
    for (const { pass, lines } of byPass.values()) addGatePassLines({ ...pass, lines });
    for (const { item, qty, periodPasses, price } of pickedRows.filter(r => !r.pass)) {
        const existing = rowWithItem(item.itemID);
        const row = existing || freeRow();
        if (!existing) fillRowWithItem(row, item);
        if (!existing && price != null) row.cells[4].querySelector('input').value = price.toFixed(2);
        const input = row.cells[3].querySelector('input');
        input.value = (existing ? Number(input.value || 0) : 0) + qty;
        if (periodPasses) {
            const ids = new Set((row.dataset.passes || '').split(' ').filter(Boolean));
            let remaining = qty;
            for (const pass of periodPasses) {
                if (remaining <= 0) break;
                ids.add(String(pass.id));
                if (!linkedPasses.some(p => p.id === pass.id)) linkedPasses.push({ id: pass.id, number: pass.number });
                remaining -= Number(pass.quantity);
            }
            row.dataset.passes = [...ids].join(' ');
            row.dataset.fromPass = '1';
        }
        calculateRowTotal(row);
    }
    if (linkedPasses.length) showGatePassBox('Gate pass ' + passNumbers() + ' added.');
    updateRowNumbers();
    calculateTotals();
    closeItemModal();
    document.getElementById('scanInput')?.focus();
}

// First row with no item and not held for a gate pass line; a new row when none is free.
function freeRow() {
    let row = [...document.querySelectorAll('#itemsBody tr')].find(r => !r.cells[1].querySelector('input').value && !r.dataset.fromPass);
    if (!row) { addNewRow(); row = document.querySelector('#itemsBody tr:last-child'); }
    return row;
}

function rowWithItem(itemId) {
    return [...document.querySelectorAll('#itemsBody tr')].find(r => r.cells[1].querySelector('input').value == itemId);
}

// Adds the pass's lines next to any items already on the invoice.
function addGatePassLines(pass) {
    linkedPasses.push({ id: pass.id, number: pass.passNumber });
    const tag = row => { row.dataset.passes = [row.dataset.passes, pass.id].filter(Boolean).join(' '); };
    if (document.getElementById('posBranch')) document.getElementById('posBranch').value = pass.branchId;
    if (!document.getElementById('refNo').value) document.getElementById('refNo').value = pass.passNumber;
    const noItem = [];
    for (const line of pass.lines) {
        const same = line.itemId && rowWithItem(line.itemId);
        if (same) {
            const q = same.cells[3].querySelector('input'); q.value = Number(q.value || 0) + Number(line.quantity); calculateRowTotal(same); tag(same);
            continue;
        }
        const row = freeRow();
        row.dataset.fromPass = '1';
        tag(row);
        setSaleUnit(row, line.unit);
        const qty = row.cells[3].querySelector('input'); qty.value = line.quantity; qty.removeAttribute('max');
        row.cells[4].querySelector('input').value = Number(line.price || 0).toFixed(2);
        if (line.itemId) {
            row.cells[1].querySelector('input').value = line.itemId;
            row.cells[2].querySelector('input').value = line.itemName || line.description || '';
        } else {
            row.cells[2].querySelector('input').placeholder = 'Pick item for: ' + line.description;
            noItem.push({ row, description: line.description });
        }
        calculateRowTotal(row);
    }
    updateRowNumbers();
    showGatePassBox('Gate pass ' + passNumbers() + ' added (last: ' + pass.passNumber + ', ' + pass.lines.length + ' line(s)). '
        + (noItem.length ? 'Pick an item for row ' + noItem.map(n => n.row.cells[0].textContent + ' (' + n.description + ')').join(', ') + '.' : ''));
    calculateTotals();
}

let periodItemQuantities = null;
let quantityLookupVersion = 0;

async function loadPeriodQuantities() {
    const version = ++quantityLookupVersion;
    const modalVersion = itemLookupVersion;
    const from = document.getElementById('itemPassFrom').value;
    const to = document.getElementById('itemPassTo').value;
    const uninvoicedOnly = document.getElementById('itemQuantitySource').value === 'uninvoiced';
    const status = document.getElementById('itemQuantityStatus');
    // The quantity source only applies once a date is chosen.
    const usesPeriod = Boolean(from || to);
    periodItemQuantities = usesPeriod ? new Map() : null;
    status.hidden = !usesPeriod;
    loadItemPicker();
    if (!usesPeriod) { refreshPickedPeriods(); return; }
    if (!from || !to || from > to) {
        status.textContent = 'Choose a valid From and To date to load gate pass quantities.';
        return;
    }
    status.textContent = 'Loading gate pass quantities…';
    const params = new URLSearchParams({ customer: document.getElementById('hftxtCustomerId').value,
        from, to, uninvoicedOnly, invoiceType: inward() ? 'Inward' : 'Outward',
        branchId: document.getElementById('posBranch')?.value || 1 });
    if (editId) params.set('saleId', editId);
    try {
        const response = await fetch('/Sale/GetGatePassItemQuantities?' + params);
        const result = await response.json();
        if (!response.ok || !result.success) throw new Error(result.message || 'Gate pass quantities unavailable.');
        if (version !== quantityLookupVersion || modalVersion !== itemLookupVersion) return;
        periodItemQuantities = new Map(result.items.map(i => [String(i.itemId), i]));
        status.textContent = !result.items.length ? 'No quantities match this date range and source.' : uninvoicedOnly
            ? 'For invoices linked to several passes, billed quantities are applied to the oldest linked pass first.'
            : 'Quantities are based on gate passes dated within this period.';
        loadItemPicker();
        refreshPickedPeriods();
    } catch (error) {
        if (version === quantityLookupVersion && modalVersion === itemLookupVersion) status.textContent = error.message;
    }
}

document.querySelectorAll('#itemQuantityFilters input, #itemQuantityFilters select').forEach(field => {
    field.addEventListener('change', loadPeriodQuantities);
});

// Dropdown 2 of the item popup: the customer's items; the search box narrows the list.
function loadItemPicker() {
    const select = document.getElementById('itemPickSelect');
    const term = (document.getElementById('itemSearchInput')?.value || '').trim().toLowerCase();
    select.replaceChildren(new Option('All items of this ' + partyWord(), ''));
    for (const i of allItems) {
        if (term && !(i.itemName.toLowerCase().includes(term) || (i.barcode || '').toLowerCase().includes(term) || (i.categoryName || '').toLowerCase().includes(term))) continue;
        const period = periodItemQuantities?.get(String(i.itemID));
        if (periodItemQuantities && !period) continue;
        select.add(new Option(period ? `${i.itemName} (${period.quantity} ${i.stockUnit || ''})` : i.itemName, i.itemID));
    }
}

async function onItemPick() {
    const select = document.getElementById('itemPickSelect');
    const item = allItems.find(i => String(i.itemID) === select.value);
    select.value = '';
    if (item) addItemFromPopup(item);
}

// Gives a hand-picked popup row the date-range quantity and price (value / quantity), or puts it back to 1 without one.
function applyPeriod(row) {
    const period = periodItemQuantities?.get(String(row.item.itemID));
    // Passes already on the invoice or listed here as their own rows are not counted twice.
    const existingPasses = (rowWithItem(row.item.itemID)?.dataset.passes || '').split(' ').concat(pickedRows.filter(r => r.pass).map(r => String(r.pass.id)));
    if (period && !period.passes.some(p => existingPasses.includes(String(p.id)))) {
        row.qty = Number(period.quantity); row.periodPasses = period.passes;
        row.price = Number(period.quantity) ? Math.round(Number(period.value) / Number(period.quantity) * 100) / 100 : null;
    } else if (row.periodPasses) { row.qty = 1; row.periodPasses = undefined; row.price = null; }
}

// Rows picked before the dates were set follow the date range once it loads or is cleared.
function refreshPickedPeriods() {
    if (!pickedRows.some(r => !r.pass)) return;
    pickedRows.filter(r => !r.pass).forEach(applyPeriod);
    renderPicked();
}

// Adds the item as a row of the popup table; it reaches the invoice on Select Item.
function addItemFromPopup(item) {
    if (!inward() && (item.itemType !== 'FinishedGoods' || customerGroupId && item.categoryID !== customerGroupId)) { popupStatus('This item is not in the customer group.'); return; }
    if (pickedRows.some(r => (r.pass ? r.line.itemId : r.item.itemID) == item.itemID)) { popupStatus('"' + item.itemName + '" is already in the list. Change its quantity there.'); return; }
    const period = periodItemQuantities?.get(String(item.itemID));
    if (periodItemQuantities && !period) return;
    const existingPasses = (rowWithItem(item.itemID)?.dataset.passes || '').split(' ');
    if (period?.passes.some(p => existingPasses.includes(String(p.id)))) {
        popupStatus('This item already includes a gate pass from the selected period. Edit its quantity on the invoice.');
        return;
    }
    const row = { item, qty: 1 };
    applyPeriod(row);
    pickedRows.push(row);
    renderPicked();
    popupStatus('Added: ' + item.itemName + '. Add more, or press Select Item.');
}

// ── New invoice ─────────────────────────────────────────────────────────────
document.getElementById('newBtn').addEventListener('click', async function () {
    if (await confirmDialog('Create new invoice? Unsaved changes will be lost.')) {
        resetForm();
    }
});

// ── Form submit ─────────────────────────────────────────────────────────────
document.getElementById('saleForm').addEventListener('submit', async function (e) {
    e.preventDefault();

    const customerId = document.getElementById('hftxtCustomerId').value;
    if (!customerId) {
        await alertDialog('Please select a ' + partyWord() + '!', { type: 'warning' });
        return;
    }

    const rows = document.querySelectorAll('#itemsBody tr');
    let hasValidItem = false;
    const missingItems = [];

    // Stock is not checked: an invoice may take it below zero.
    rows.forEach(row => {
        const itemName = row.cells[2].querySelector('input').value;
        const qty      = parseFloat(row.cells[3].querySelector('input').value) || 0;

        if (gatePassMode() && !row.cells[1].querySelector('input').value && qty > 0) missingItems.push(row.cells[0].textContent);
        if (itemName && qty > 0) hasValidItem = true;
    });

    if (missingItems.length > 0) {
        await alertDialog('Pick an item for row ' + missingItems.join(', ') + ' before saving.', { type: 'warning' });
        return;
    }

    if (!hasValidItem) {
        await alertDialog('Please add at least one item with quantity!', { type: 'warning' });
        return;
    }

    // Build items array (skip empty rows)
    const items = [];
    rows.forEach(row => {
        const itemId = row.cells[1].querySelector('input').value;
        const qty    = parseFloat(row.cells[3].querySelector('input').value) || 0;
        if (!itemId || qty <= 0) return;

        items.push({
            ItemId:    parseInt(itemId),
            Desc:      row.cells[2].querySelector('input').value,
            Quantity:  qty,
            SalePrice: parseFloat(row.cells[4].querySelector('input').value) || 0,
            DiscPer:   parseFloat(row.cells[5].querySelector('input').value) || 0,
            DiscAmt:   parseFloat(row.cells[6].querySelector('input').value) || 0,
            Total:     parseFloat(row.cells[7].querySelector('input').value) || 0
        });
    });

    const payload = {
        SaleId:      editId,
        IsInward:    inward(),
        ProductionOrderId: savedProductionOrderId || null,
        GatePassId:  linkedPasses[0]?.id || null,
        GatePassIds: linkedPasses.map(p => p.id),
        SaleDate:    document.getElementById('invoiceDate').value,
        CustomerID:  customerId,
        BranchID:    Number(document.getElementById("posBranch")?.value || 1),
        PaymentMode: parseInt(document.getElementById('paymentMode').value),
        RefNo:       document.getElementById('refNo').value || null,
        Remarks:     document.getElementById('remarks').value || null,
        GSTPer:      parseFloat(document.getElementById('gstPercent').value)  || 0,
        GSTAmount:   parseFloat(document.getElementById('gstAmount').value)   || 0,
        FreightExp:  parseFloat(document.getElementById('freight').value)     || 0,
        OtherExp:    parseFloat(document.getElementById('otherExp').value)    || 0,
        Discount:    parseFloat(document.getElementById('discAmount').value)  || 0,
        TotalAmount: parseFloat(document.getElementById('invoiceTotal').value)|| 0,
        NetAmount:   parseFloat(document.getElementById('netAmount').textContent) || 0,
        Items:       items
    };

    const url = editId ? '/Sale/Update' : '/Sale/Save';
    fetch(url, {
        method:  'POST',
        headers: { 'Content-Type': 'application/json' },
        body:    JSON.stringify(payload)
    })
        .then(res => res.json())
        .then(async data => {
            if (data.success) {
                if (window.posMarkSaved) window.posMarkSaved();
                await alertDialog('✅ ' + data.message);
                if (editId) {
                    window.location.href = '/Sale/List';
                } else {
                    resetForm();
                }
            } else {
                await alertDialog('❌ ' + (data.message || 'Unknown error'));
            }
        })
        .catch(async err => {
            console.error(err);
            await alertDialog('Error saving sale invoice.', { type: 'error' });
        });
});

// ── Customer modal ──────────────────────────────────────────────────────────
document.getElementById('btnCustomerAccount').addEventListener('click', function (e) {
    e.preventDefault();
    openCustomerModal();
});

function openCustomerModal() {
    document.getElementById('customerModal').classList.add('show');
    loadCustomers();
}

function closeCustomerModal() {
    document.getElementById('customerModal').classList.remove('show');
    selectedCustomer = null;
    document.getElementById('selectCustomerBtn').disabled = true;
    document.querySelectorAll('#customerTableBody tr').forEach(r => r.classList.remove('selected'));
}

function loadCustomers() {
    const tbody = document.getElementById('customerTableBody');
    tbody.innerHTML = '<tr><td colspan="6" style="text-align: center; padding: 2rem;">Loading customers...</td></tr>';

    const type = invoiceType();
    fetch(inward() ? '/Sale/GetInwardParties' : '/Sale/GetCustomerGroups')
        .then(response => response.json())
        .then(data => {
            if (type !== invoiceType()) return;
            if (data.success && data.customers && data.customers.length > 0) {
                allCustomers = data.customers;
                const groups=document.getElementById('customerGroupFilter'),value=groups.value;groups.replaceChildren(new Option('All Groups — Finished Goods',''));
                if(!inward())for(const c of allCustomers)groups.add(new Option(c.partyName,c.groupId));groups.value=value;searchCustomers();
            } else {
                showCustomerEmptyState();
            }
        })
        .catch(error => {
            console.error('Error loading customers:', error);
            tbody.innerHTML = '<tr><td colspan="6" style="text-align: center; padding: 2rem; color: #dc3545;">Error loading customers. Please try again.</td></tr>';
        });
}

function displayCustomers(customers) {
    const tbody      = document.getElementById('customerTableBody');
    const emptyState = document.getElementById('customerEmptyState');

    if (customers.length === 0) { showCustomerEmptyState(); return; }

    emptyState.style.display = 'none';
    tbody.innerHTML = '';

    customers.forEach(customer => {
        const row = document.createElement('tr');
        row.setAttribute('data-customer-id', customer.partyId);
        row.innerHTML = `
            <td>${escapeHtml(customer.partyName)}</td>
            <td><span class="party-badge party-badge-${customer.partyType}">${formatPartyType(customer.partyType)}</span></td>
            <td>${escapeHtml(customer.contactPerson || '-')}</td>
            <td>${escapeHtml(customer.phone || '-')}</td>
            <td>${escapeHtml(customer.email || '-')}</td>
            <td>${inward() ? '-' : parseFloat(customer.openingBalance || 0).toFixed(2)}</td>
        `;
        row.addEventListener('click', function () {
            selectCustomerRow(this, customer);
        });
        tbody.appendChild(row);
    });
}

function showCustomerEmptyState() {
    document.getElementById('customerTableBody').innerHTML = '';
    document.getElementById('customerEmptyState').style.display = 'block';
}

function formatPartyType(type) {
    if (type === 'supplier') return 'Supplier';
    if (type === 'customer') return 'Customer';
    if (type === 'both')     return 'Both';
    if (type === 'rawgroup') return 'Raw Material group';
    if (type === 'fggroup')  return 'Finished Goods group';
    if (type === 'passname') return 'Gate pass name';
    return type;
}

function selectCustomerRow(row, customer) {
    document.querySelectorAll('#customerTableBody tr').forEach(r => r.classList.remove('selected'));
    row.classList.add('selected');
    selectedCustomer = customer;
    document.getElementById('selectCustomerBtn').disabled = false;
}

function selectCustomer() {
    if (!selectedCustomer) return;

    const old=document.getElementById('hftxtCustomerId').value;
    const changed=inward()?old!==String(selectedCustomer.partyId):customerGroupId!==selectedCustomer.groupId;
    if(changed&&old){document.getElementById('itemsBody').replaceChildren();rowCounter=0;addNewRow();allItems=[];itemLookupVersion++;dropUnusedPasses();}
    customerGroupId=selectedCustomer.groupId??null;
    document.getElementById('hftxtCustomerId').value    = selectedCustomer.partyId;
    document.getElementById('customerAccount').value   = selectedCustomer.partyName;

    let details = '';
    if (selectedCustomer.contactPerson) details += '\nContact: ' + selectedCustomer.contactPerson;
    if (selectedCustomer.phone)         details += '\nPhone: '   + selectedCustomer.phone;
    if (selectedCustomer.email)         details += '\nEmail: '   + selectedCustomer.email;
    if (selectedCustomer.address)       details += '\nAddress: ' + selectedCustomer.address;

    document.getElementById('customerDetails').value = details.trimStart();
    closeCustomerModal();
}

function searchCustomers() {
    const q = document.getElementById('customerSearchInput').value.toLowerCase();
    const group=document.getElementById("customerGroupFilter").value;
    const customers=allCustomers.filter(c=>!group||String(c.groupId)===group);
    if (!q) { displayCustomers(customers); return; }

    const filtered = customers.filter(c =>
        c.partyName.toLowerCase().includes(q) ||
        (c.phone         && c.phone.includes(q)) ||
        (c.email         && c.email.toLowerCase().includes(q)) ||
        (c.contactPerson && c.contactPerson.toLowerCase().includes(q))
    );
    displayCustomers(filtered);
}

document.getElementById('customerModal').addEventListener('click', function (e) {
    if (e.target === this) closeCustomerModal();
});

// ── Item modal ──────────────────────────────────────────────────────────────
async function openItemLookup(button) {
    if (!document.getElementById('hftxtCustomerId').value) { await alertDialog('Select the customer account first.'); return; }
    currentRow = button.closest('tr');
    document.getElementById('itemModal').classList.add('show');
    loadItems();
}

function closeItemModal() {
    document.getElementById('itemModal').classList.remove('show');
    itemLookupVersion++;selectedItem = null;
    currentRow   = null;
    clearPicked();
    document.querySelectorAll('#itemTableBody tr').forEach(r => r.classList.remove('selected'));
}

async function loadItems() {
    allItems=[];document.getElementById('categoryFilter').replaceChildren(new Option('Gate pass (optional)',''));document.getElementById('itemPickSelect').replaceChildren(new Option('All items of this '+partyWord(),''));popupStatus('');
    const version=++itemLookupVersion,customer=document.getElementById('hftxtCustomerId').value,tbody=document.getElementById('itemTableBody');
    loadPeriodQuantities();
    clearPicked();selectedItem=null;
    try{
        if(!customer)throw new Error('Select the customer account first.');
        loadGatePassOptions(customer,version);
        let page=1,items=[],data;do{const url='/Sale/GetItemOptions?customer='+encodeURIComponent(customer)+'&branchId='+encodeURIComponent(document.getElementById('posBranch')?.value||1)+'&page='+(page++)+typeQuery();
            const response=await fetch(url);data=await response.json();if(!response.ok||!data.success)throw new Error(data.message||'Items unavailable');items.push(...data.items);
        }while(data.items.length&&items.length<data.totalCount);
        if(version!==itemLookupVersion||customer!==document.getElementById('hftxtCustomerId').value||!document.getElementById('itemModal').classList.contains('show'))return;
        allItems=items;loadItemPicker();
    }catch(e){if(version===itemLookupVersion)popupStatus(e.message);}
}
function setSaleUnit(row,unit){
    row.dataset.unit=['kg','pcs','in'].includes(unit)?unit:'';const input=row.cells[3].querySelector('input');input.step=unit==='pcs'?'1':'0.001';
    if(row.querySelector('.sale-unit'))row.querySelector('.sale-unit').textContent=row.dataset.unit.toUpperCase();
}


async function selectItem() {
    if (!selectedItem || !currentRow) return;
    if(!inward()&&(selectedItem.itemType!=='FinishedGoods'||customerGroupId&&selectedItem.categoryID!==customerGroupId)){await alertDialog('Choose an item from the selected Finished Goods group.');return;}

    // ── Prevent duplicate item rows ───────────────────────────────────────
    const allRows = document.querySelectorAll('#itemsBody tr');
    for (const row of allRows) {
        if (row !== currentRow) {
            const existingId = row.cells[1].querySelector('input').value;
            if (existingId && existingId == selectedItem.itemID) {
                await alertDialog(`⚠️ "${escapeHtml(selectedItem.itemName)}" is already added in row ${row.cells[0].textContent}.\nPlease update the quantity in that row instead.`);
                closeItemModal();
                return;
            }
        }
    }

    fillRowWithItem(currentRow, selectedItem);
    closeItemModal();
    document.getElementById("scanInput")?.focus();
}

// Puts an item's id, name and price into a sale row.
function fillRowWithItem(row, item) {
    setSaleUnit(row, item.stockUnit);
    const qtyInput = row.cells[3].querySelector('input');
    row.cells[1].querySelector('input').value = item.itemID;
    row.cells[2].querySelector('input').value = item.itemName;
    row.cells[4].querySelector('input').value = parseFloat(item.salePrice).toFixed(2);
    qtyInput.removeAttribute('max');
    if (Number(qtyInput.value) === 0) qtyInput.value = 1;
    calculateRowTotal(row);
}

// The search box narrows the items dropdown.
function filterItems() { loadItemPicker(); }

document.getElementById('itemModal').addEventListener('click', function (e) {
    if (e.target === this) closeItemModal();
});

document.addEventListener('keydown', function (e) {
    if (e.key !== 'Escape') return;
    if (document.getElementById('customerModal').classList.contains('show')) closeCustomerModal();
    if (document.getElementById('itemModal').classList.contains('show'))     closeItemModal();
});
document.getElementById('scanInput')?.addEventListener('keydown', async e => {
    if (e.key !== 'Enter') return; e.preventDefault();
    const code = e.target.value.trim(); if (!code) return;
    const result = await fetch('/Sale/GetItemOptions?customer='+encodeURIComponent(document.getElementById('hftxtCustomerId').value)+'&branchId='+encodeURIComponent(document.getElementById('posBranch')?.value||1)+'&search=' + encodeURIComponent(code) + typeQuery());
    if (!result.ok) return;
    const data = await result.json(); const item = data.items?.find(i => i.barcode === code);
    if (!item) { await alertDialog('Barcode not found.', {type:'warning'}); return; }
    const existing = [...document.querySelectorAll('#itemsBody tr')].find(r => r.cells[1].querySelector('input').value == item.itemID);
    if (existing) {
        const qty = existing.cells[3].querySelector('input');
        qty.value = Number(qty.value) + 1; calculateRowTotal(existing);
    } else {
        let row = [...document.querySelectorAll('#itemsBody tr')].find(r => !r.cells[1].querySelector('input').value);
        if (!row) { addNewRow(); row = document.querySelector('#itemsBody tr:last-child'); }
        currentRow = row; selectedItem = item; await selectItem();
    }
    e.target.value = ''; e.target.dispatchEvent(new Event('input', {bubbles:true})); e.target.focus();
});
document.addEventListener('keydown', e => {
    if (e.ctrlKey && e.key === 'Enter') { e.preventDefault(); document.getElementById('saleForm').requestSubmit(); }
    if (e.altKey && e.key.toLowerCase() === 'a') { e.preventDefault(); addNewRow(); }
});

function updateCashChange() {
    const cash = document.getElementById('cashTender'); if (!cash) return;
    cash.hidden = document.getElementById('paymentMode').value !== '1';
    const received = Number(document.getElementById('cashReceived').value || 0);
    const total = Number(document.getElementById('netAmount').textContent || 0);
    document.getElementById('cashChange').textContent = Math.max(0, received - total).toFixed(2);
}
document.getElementById('paymentMode').addEventListener('change', updateCashChange);
document.getElementById('saleForm').addEventListener('input', updateCashChange);
