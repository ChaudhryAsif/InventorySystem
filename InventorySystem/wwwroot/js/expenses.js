(() => {
    'use strict';
    const page=document.getElementById('exPage');if(!page)return;
    const $=id=>document.getElementById(id), modal=$('exModal');
    let busy=false, seq=0, loaded;
    const iso=d=>d.getFullYear()+'-'+String(d.getMonth()+1).padStart(2,'0')+'-'+String(d.getDate()).padStart(2,'0');
    const money=n=>Number(n||0).toLocaleString(undefined,{minimumFractionDigits:2,maximumFractionDigits:2});
    function message(text,error=false){const m=modal.open?$('exModalMessage'):$('exMessage');m.hidden=!text;m.textContent=text||'';m.classList.toggle('error',error);m.classList.remove('ex-filter-error');}
    async function request(url,body){
        const response=await fetch(url,body===undefined?{headers:{Accept:'application/json'}}:{method:'POST',headers:{'Content-Type':'application/json',Accept:'application/json','X-CSRF-TOKEN':document.querySelector('meta[name="csrf-token"]')?.content||'','X-Request-ID':crypto.randomUUID()},body:JSON.stringify(body)});
        const result=await response.json().catch(()=>null);
        if(!response.ok||!result?.success)throw Error(result?.message||'Unable to complete the request. Reload to check the saved result.');
        return result;
    }
    function cell(text,cls){const td=document.createElement('td');td.textContent=text;if(cls)td.className=cls;return td;}
    const filters = {
        exMonth: 'month', exFilterCategory: 'categoryId', exFilterRelated: 'relatedTo',
        exSearch: 'search', exFrom: 'dateFrom', exTo: 'dateTo',
        exMin: 'minAmount', exMax: 'maxAmount', exStatus: 'status'
    };
    function controls(){
        page.querySelectorAll('button,input,select').forEach(el=>{
            if(!Object.hasOwn(filters,el.id))el.disabled=busy;
        });
        $('exPrint').disabled=busy || !loaded?.data.length;
    }
    async function run(fn){if(busy)return;busy=true;controls();try{await fn();}catch(e){message(e.message,true);}finally{busy=false;controls();}}
    function printExpenses(rows, summary, single=false){
        const source=$('exPrintContent');
        const report=document.createElement('article');
        report.className='ex-print';
        function add(parent,tag,value){
            const element=document.createElement(tag);
            element.textContent=value;
            parent.appendChild(element);
            return element;
        }
        const header=add(report,'header','');
        header.className='ex-print-header';
        const brand=$('exPrintBrand').content.firstElementChild.cloneNode(true);
        const logo=brand.querySelector('img');
        logo.src=new URL(logo.getAttribute('src'),document.baseURI).href;
        header.appendChild(brand);
        add(header,'p',single ? 'Expense record' : 'Expense report').className='ex-print-label';
        add(header,'h1',single ? rows[0].category : 'Expenses');
        if(single){
            const row=rows[0];
            const details=add(report,'dl','');
            details.className='ex-print-details';
            for(const [label,value] of [
                ['Date',row.expenseDate.slice(0,10)],['Voucher',row.voucherNo],
                ['Status',row.status==='Void'?'Voided':row.status]
            ]){
                const detail=add(details,'div','');
                add(detail,'dt',label);
                add(detail,'dd',value);
            }
            const description=add(report,'section','');
            description.className='ex-print-description';
            add(description,'h2','Description');
            add(description,'p',row.description);
            addTotal('Amount',row.amount);
        }else{
            if(summary)add(report,'p',summary).className='ex-print-filters';
            printCategories();
        }
        source.replaceChildren(report);
        if(PrintTab.open('#exPrintContent', { autoPrint: false })===false){
            message('Allow pop-ups for this site to open the expense print preview.',true);
        }

        function addTotal(label,amount){
            const total=add(report,'div','');
            total.className='ex-print-total';
            add(total,'span',label);
            add(total,'strong',money(amount));
        }

        function printCategories(){
            const categories=new Map();
            for(const row of rows){
                if(!categories.has(row.category))categories.set(row.category,[]);
                categories.get(row.category).push(row);
            }
            const sum=items=>items.reduce((total,row)=>total+Math.round(Number(row.amount)*100),0)/100;
            for(const [category,items] of [...categories].sort(([a],[b])=>a.localeCompare(b))){
                const table=add(report,'table','');
                const head=table.createTHead();
                const heading=add(head.insertRow(),'th',category);
                heading.colSpan=5;
                heading.className='ex-print-category';
                const columns=head.insertRow();
                for(const label of ['Date','Voucher','Description','Amount','Status']){
                    const th=add(columns,'th',label);
                    th.scope='col';
                    if(label==='Amount')th.className='num';
                }
                const body=table.createTBody();
                for(const row of items){
                    body.insertRow().append(cell(row.expenseDate.slice(0,10)),cell(row.voucherNo),
                        cell(row.description),cell(money(row.amount),'num'),cell(row.status==='Void'?'Voided':row.status));
                }
                const subtotal=body.insertRow();
                subtotal.className='ex-print-subtotal';
                const label=cell('Category subtotal','ex-total');
                label.colSpan=3;
                subtotal.append(label,cell(money(sum(items)),'num'),cell(''));
            }
            addTotal('Grand total',sum(rows));
        }
    }
    function render(result){
        const body=$('exRows');body.replaceChildren();
        for(const row of result.data){
            const tr=document.createElement('tr');if(row.status==='Void')tr.className='ex-void';
            tr.append(cell(row.expenseDate.slice(0,10)),cell(row.voucherNo),cell(row.category),cell(row.relatedTo),cell(row.description),cell(money(row.amount),'num'),cell(row.status));
            const td=document.createElement('td');
            const actions=document.createElement('div');
            actions.className='ex-row-actions';
            const print=document.createElement('button');
            print.type='button';print.className='pr-secondary';print.textContent='Print';
            print.addEventListener('click',()=>printExpenses([row],'',true));
            actions.appendChild(print);
            if(row.status==='Posted'){const b=document.createElement('button');b.type='button';b.className='pr-secondary';b.textContent='Void';b.addEventListener('click',()=>voidExpense(row));actions.appendChild(b);}
            td.appendChild(actions);
            tr.appendChild(td);body.appendChild(tr);
        }
        if(!result.data.length){const tr=document.createElement('tr'),td=cell('No expenses found.');td.colSpan=8;tr.appendChild(td);body.appendChild(tr);}
        const foot=$('exFoot');foot.replaceChildren();
        const tr=document.createElement('tr');tr.className='mp-total';const t=cell('Total');t.colSpan=5;tr.append(t,cell(money(result.total),'num'),cell(''),cell(''));foot.appendChild(tr);
        $('exLimit').hidden=!result.limited;
    }
    function readFilters(){
        const query=new URLSearchParams();
        const labels=[];
        let advanced=0;
        for(const [id,name] of Object.entries(filters)){
            const field=$(id), value=field.value.trim();
            if(!value)continue;
            query.set(name,value);
            const text=field.selectedOptions?.[0]?.textContent ?? value;
            labels.push(`${field.closest('label').firstChild.textContent.trim()} ${text}`);
            if(field.closest('#exAdvanced') && (name!=='status' || value!=='Posted'))advanced++;
        }
        return {query,labels,advanced};
    }
    let applied;
    function applyFilters(){
        applied=readFilters();
        return load();
    }
    function showAdvancedCount(count){
        const indicator=$('exAdvancedCount');
        indicator.textContent=count ? `(${count} applied)` : '';
        indicator.hidden=!count;
    }
    async function load(){
        const ticket=++seq;
        const {query,labels,advanced}=applied;
        loaded=null;
        controls();
        try{
            const result=await request('/Accounts/GetExpenses?'+query);
            if(ticket!==seq)return;
            if($('exMessage').classList.contains('ex-filter-error'))message('');
            const summary=result.limited ? [...labels,'Latest 1,000 matching expenses'] : labels;
            loaded={data:result.data,summary:summary.join(' · ')};
            render(result);
            showAdvancedCount(advanced);
            controls();
        }catch(e){
            if(ticket!==seq)return;
            $('exRows').replaceChildren();$('exFoot').replaceChildren();$('exLimit').hidden=true;
            showAdvancedCount(0);
            $('exMessage').hidden=false;$('exMessage').textContent=e.message;
            $('exMessage').classList.add('error','ex-filter-error');
        }
    }
    async function voidExpense(row){
        if(!await confirmDialog('Void this expense of '+money(row.amount)+' ('+row.description+') and cancel voucher '+row.voucherNo+'?'))return;
        await run(async()=>{const r=await request('/Accounts/VoidExpense',{expenseEntryId:row.expenseEntryId,rowVersion:row.rowVersion});message(r.message);});
        await load();
    }
    // "Freight & Cartage - Inward (Purchase)" shows as "Inward (Purchase)" under a "Freight & Cartage" heading.
    function addGrouped(select,list){
        const groups=new Map();
        for(const c of list){
            const i=c.accountName.indexOf(' - ');
            if(i<=0){select.add(new Option(c.accountName,c.accountHeadId));continue;}
            const label=c.accountName.slice(0,i);let group=groups.get(label);
            if(!group){group=document.createElement('optgroup');group.label=label;groups.set(label,group);select.appendChild(group);}
            group.appendChild(new Option(c.accountName.slice(i+3),c.accountHeadId));
        }
    }
    function openModal(){
        $('exForm').reset();$('exDate').value=iso(new Date());$('exModalMessage').hidden=true;$('exMessage').hidden=true;
        modal.showModal();$('exCategory').focus();
    }
    async function save(keepOpen){
        if(!$('exForm').reportValidity())return;
        await run(async()=>{
            const r=await request('/Accounts/SaveExpense',{expenseDate:$('exDate').value,accountHeadId:Number($('exCategory').value),description:$('exDescription').value,amount:Number($('exAmount').value),relatedTo:$('exRelated').value});
            if(keepOpen){$('exDescription').value='';$('exAmount').value='';message(r.message);$('exDescription').focus();}
            else{modal.close();message(r.message);}
        });
        await load();
    }
    $('exNew').addEventListener('click',openModal);
    modal.querySelectorAll('[data-close]').forEach(b=>b.addEventListener('click',()=>modal.close()));
    $('exForm').addEventListener('submit',e=>{e.preventDefault();save(false);});
    $('exSaveNew').addEventListener('click',()=>save(true));
    $('exPrint').addEventListener('click',()=>{
        if(loaded?.data.length)printExpenses(loaded.data,loaded.summary);
    });
    const filterForm=$('exFilters');
    filterForm.addEventListener('submit',event=>{
        event.preventDefault();
        applyFilters();
    });
    function resetFilters(){
        filterForm.reset();
        $('exMonth').value=iso(new Date()).slice(0,7);
    }
    $('exResetFilters').addEventListener('click',()=>{
        resetFilters();
        $('exAdvanced').open=false;
        applyFilters();
    });
    $('exMonth').addEventListener('change',()=>{
        if($('exMonth').value)$('exFrom').value=$('exTo').value='';
    });
    for(const id of ['exFrom','exTo'])$(id).addEventListener('change',()=>{
        if($(id).value)$('exMonth').value='';
    });
    (async()=>{
        $('exDate').max=iso(new Date());
        resetFilters();
        applyFilters();
        try{
            const cats=(await request('/Accounts/GetExpenseCategories')).data, every=(await request('/Accounts/GetExpenseCategories?all=true')).data;
            addGrouped($('exCategory'),cats);
            for(const c of every)$('exFilterCategory').add(new Option(c.accountName,c.accountHeadId));
        }catch(e){message(e.message,true);}
    })();
})();
