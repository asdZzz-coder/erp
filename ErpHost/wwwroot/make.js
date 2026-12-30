'use strict';
// ---------- 生產：工令、BOM、缺料計算、毛利 ----------
const WO = { todo: ['未開始', ''], doing: ['進行中', 'b'], made: ['已完工', 'g'], done: ['已結案', ''] };
const STEP = { todo: ['未開始', ''], doing: ['進行中', 'b'], done: ['完成', 'g'] };
const sec = (title, ...rest) => h('div', { class: 'sec no-print' }, h('h2', {}, title), h('span', { class: 'sp' }), ...rest.flat().filter(Boolean));

async function orderPage(id) {
  const r = await api('/workorders/' + id), open = !r.closed, plan = me.prod && open, left = r.machines - r.finished_q, hours = r.labor.reduce((a, l) => a + l.hours_q, 0);
  const post = (path, body, msg) => async () => { await api(path, body); toast(msg); render(); };
  const finish = () => {
    const key = newKey(), f = fields([['qty', '入庫數量', { num: true }], ['date', '日期', { type: 'date', def: me.today, max: me.today }], ['person', '經手人'], ['note', '備註', { wide: true }]], { qty: left });
    modal('完工入庫：' + r.product_no, [f.el, h('p', { class: 'mute sm' }, '到目前為止的材料、人工、外包和其他費用，會依台數轉成成品的庫存成本。費用還沒登記完的話，請先登記再入庫。')],
      [['確認入庫', async () => { const v = f.read(); await api('/docs', { key, kind: 'finish', date: v.date, workOrderId: r.id, person: v.person, note: v.note, lines: [{ itemId: r.product_id, qty: v.qty }] }); toast('已完工入庫'); render(); }]]);
  };
  const profit = me.profit && r.income_p !== undefined ? r.income_p - r.cost.total_m : null;
  return [printHead('工令單'), head(h('span', {}, '工令 ' + r.no + ' ', h('span', { class: 'no-print' }, tag(WO[r.state]))), me.master && btn('修改', () => editOrder(r, render)), printBtn(), me.stock && r.usage.length > 0 && link('#/docs/new/return?order=' + id, '退料'), open && btn('報工', () => addLabor(r)), me.stock && open && link('#/docs/new/issue?order=' + id, '出料'),
    (me.prod || me.stock) && open && r.product_id && left > 0 && btn('完工入庫', finish, 'pri')),
    h('div', { class: 'card' }, kv(['機種', r.model], ['客戶', r.customer], ['案名', r.project], ['台數', r.machines], r.product_id && ['成品 / 已入庫', [h('a', { href: '#/items/' + r.product_id }, r.product_no), '　' + qty(r.finished_q) + ' / ' + r.machines]], r.so_id && ['客戶訂單', h('a', { href: '#/sos/' + r.so_id }, r.so_no)], ['預計開工', r.start], ['交期', dueText(r.due, ['todo', 'doing'].includes(r.state))])),
    me.cost && h('div', { class: 'card no-print' }, sec('成本'), kv(['材料', money(r.cost.material_m)], ['人工（' + qty(r.cost.hours_q) + ' 小時）', money(r.cost.labor_m)], ['外包', money(r.cost.outside_m)], ['其他費用', money(r.cost.other_m)], ['成本合計', h('b', {}, '$' + money(r.cost.total_m))],
      profit !== null && ['訂單金額（未稅）', money(r.income_p)], profit !== null && ['毛利', h('b', { class: profit < 0 ? 'red' : 'good' }, '$' + money(profit) + (r.income_p ? '（' + money(profit / r.income_p * 100, 1) + '%）' : ''))])),

    sec('工序與進度', plan && btn('編輯工序', () => editSteps(r), 'mini')),
    h('div', { class: 'card flush' }, table([['工序', s => s.name], ['負責', s => s.person], ['預計完成', s => dueText(s.due, s.status !== 'done'), 'nw'], ['預估工時', s => qty(s.est_q || null), 'n'], ['實際工時', s => h('span', { class: s.est_q > 0 && s.hours_q > s.est_q ? 'red' : '' }, qty(s.hours_q || null)), 'n'], ['狀態', s => [tag(STEP[s.status]), s.done_at && h('span', { class: 'mute sm' }, '　' + s.done_at.slice(0, 10))]],
      open && ['', s => h('div', { class: 'btns' }, s.status === 'todo' && btn('開始', post('/steps/' + s.id + '/action', { action: 'doing' }, s.name + '：開始'), 'mini'), s.status !== 'done' && btn('完成', post('/steps/' + s.id + '/action', { action: 'done' }, s.name + '：完成'), 'mini'), s.status !== 'todo' && btn('退回', post('/steps/' + s.id + '/action', { action: s.status === 'done' ? 'doing' : 'todo' }, '已退回'), 'mini')), 'no-print']], r.step_list, null, '還沒有設定工序')),

    sec('用料', plan && btn('編輯用料', () => editMaterials(r), 'mini'), plan && r.product_id && r.bom_id && btn('從 BOM 重新帶入', () => {
      const f = fields([['explode', '半成品直接展開成零件（不另外開半成品的工令）', { check: true, wide: true }]]);
      modal('從 BOM 重新帶入', [h('p', {}, '會用目前的 BOM × ' + r.machines + ' 台取代下面的用料清單。已經出的料不受影響。'), f.el], [['帶入', async () => { await api('/workorders/' + id + '/loadbom', { bomId: r.bom_id, explode: f.read().explode }); toast('已帶入'); render(); }]]);
    }, 'mini')),
    h('div', { class: 'card flush' }, table([['料號', m => h('a', { href: '#/items/' + m.item_id }, m.part_no), 'nw'], ['名稱 / 規格', m => [itemText(m), m.note && h('div', { class: 'mute sm' }, m.note)]], ['需要', m => qty(m.qty_q) + ' ' + m.unit, 'n'], ['已領', m => qty(m.issued_q), 'n'], ['還沒領', m => qty(m.left_q || null), 'n'], ['庫存', m => h('span', { class: m.stock_q < m.left_q ? 'red' : '' }, qty(m.stock_q)), 'n'], ['替代料', m => m.alt_no ? m.alt_no + '（庫存 ' + qty(m.alt_stock_q) + '）' : '']], r.materials, null, r.product_id && !r.bom_id ? '這個成品還沒有 BOM' : '還沒有用料清單')),

    h('div', { class: 'no-print' }, h('h2', {}, '實際用掉的料（出料減退料）'),
      h('div', { class: 'card flush' }, table([['料號', u => u.part_no, 'nw'], ['名稱 / 規格', itemText], ['數量', u => qty(u.qty_q) + ' ' + u.unit, 'n'], me.cost && ['成本', u => money(u.value_m, 2), 'n']], r.usage, u => '#/items/' + u.item_id, '還沒有出料')),
      h('div', { class: 'two' },
        h('div', { class: 'card' }, sec('報工' + (hours ? '（' + qty(r3(hours)) + ' 小時）' : ''), open && btn('報工', () => addLabor(r), 'mini')), table([['日期', l => l.date, 'nw'], ['人員', l => l.worker], ['工序', l => l.step || ''], ['工時', l => qty(l.hours_q), 'n'], ['備註', l => l.note], open && ['', l => (me.prod || l.created_by === me.id) && btn('刪除', () => ask('刪除報工', '確定要刪除 ' + l.worker + ' ' + l.date + ' 的 ' + qty(l.hours_q) + ' 小時嗎？', '刪除', post('/labor/' + l.id + '/void', {}, '已刪除'), 'danger'), 'mini danger')]], r.labor, null, '還沒有報工')),
        h('div', { class: 'card' }, sec('外包加工', me.buy && open && link('#/pos/new?wo=' + id, '開外包採購單', 'btn mini')), table([['採購單', o => o.no, 'nw'], ['廠商', o => o.supplier], ['項目', o => [o.name, o.note && h('div', { class: 'mute sm' }, o.note)]], ['數量', o => qty(o.received_q) + ' / ' + qty(o.qty_q), 'n'], ['預計完成', o => dueText(o.expected, ['ordered', 'partial'].includes(o.status)), 'nw'], me.cost && ['已發生', o => money(o.value_m), 'n']], r.outside, o => '#/pos/' + o.id, '沒有外包')),
        me.cost && h('div', { class: 'card' }, sec('其他費用', open && btn('新增費用', () => addWoCost(r), 'mini')), table([['日期', c => c.date, 'nw'], ['說明', c => c.descr], ['金額', c => money(c.amount_m, 2), 'n'], open && ['', c => btn('刪除', () => ask('刪除費用', '確定要刪除「' + c.descr + '」嗎？', '刪除', post('/wocosts/' + c.id + '/void', {}, '已刪除'), 'danger'), 'mini danger')]], r.costs, null, '沒有其他費用')),
        h('div', { class: 'card' }, h('h2', {}, '單據'), table([['單號', d => d.no], ['種類', docTag], ['日期', d => d.date, 'nw'], ['備註', d => d.note]], r.docs, d => '#/docs/' + d.id, '沒有單據')),
        h('div', { class: 'card' }, h('h2', {}, '請購'), table([['單號', d => d.no], ['日期', d => d.date, 'nw'], ['狀態', d => tag(REQ[d.status])], ['備註', d => d.note]], r.reqs, d => '#/reqs/' + d.id, '沒有請購')))),
    sign('生管', '製造', '品管', '主管')];
}

function addLabor(r) {
  const key = newKey(), now = r.step_list.find(s => s.status === 'doing') || r.step_list.find(s => s.status === 'todo');
  const f = fields([['date', '日期', { type: 'date', def: me.today, max: me.today }], ['worker', '人員', { def: me.display }], r.step_list.length > 0 && ['stepId', '工序', { options: [['', '不指定'], ...r.step_list.map(s => [s.id, s.name])], def: now?.id }], ['hours', '工時（小時）', { num: true }], ['note', '備註', { wide: true }]], { hours: '' });
  modal('報工：' + r.no, f.el, [['儲存', async () => { const v = f.read(); await api('/workorders/' + r.id + '/labor', { key, ...v, stepId: v.stepId ? Number(v.stepId) : null }); toast('已報工'); render(); }]]);
}
function addWoCost(r) {
  const key = newKey(), f = fields([['date', '日期', { type: 'date', def: me.today, max: me.today }], ['descr', '說明', { suggest: ['運費', '安裝差旅費', '檢驗費', '設計費', '模具費'] }], ['amount', '金額（未稅）', { num: true }]], { amount: '' });
  modal('新增費用：' + r.no, [f.el, h('p', { class: 'mute sm' }, '有開採購單的外包加工不用在這裡填，進貨時會自動算進來。')], [['儲存', async () => { await api('/workorders/' + r.id + '/costs', { key, ...f.read() }); toast('已新增'); render(); }]]);
}

function editSteps(r) {
  const rows = r.step_list.map(s => ({ id: s.id, name: s.name, due: s.due || '', person: s.person, est: s.est_q || '' })), body = h('tbody');
  const cell = (s, k, type, w) => { const i = h('input', { type: type === 'date' ? 'date' : 'text', value: s[k], style: 'width:' + w + 'px', 'aria-label': k }); i.addEventListener('input', () => { s[k] = i.value; }); return h('td', {}, i); };
  const draw = () => body.replaceChildren(...rows.map((s, i) => h('tr', {}, cell(s, 'name', '', 170), cell(s, 'person', '', 100), cell(s, 'due', 'date', 150), cell(s, 'est', '', 80),
    h('td', { class: 'nw' }, h('button', { type: 'button', class: 'mini', disabled: i === 0, 'aria-label': '往上移', onclick: () => { rows.splice(i - 1, 0, rows.splice(i, 1)[0]); draw(); } }, '↑'), ' ', h('button', { type: 'button', class: 'mini danger', onclick: () => { rows.splice(i, 1); draw(); } }, '移除')))));
  const add = name => rows.push({ name, due: '', person: '', est: '' });
  draw();
  modal('編輯工序：' + r.no, [h('table', { class: 'lines' }, h('thead', {}, h('tr', {}, ['工序', '負責', '預計完成', '預估工時', ''].map(t => h('th', {}, t)))), body), h('br'),
    h('div', { class: 'btns' }, h('button', { type: 'button', onclick: () => { add(''); draw(); body.lastChild.querySelector('input').focus(); } }, '加一個工序'), h('button', { type: 'button', onclick: () => { me.steps.split(/[、,，\s]+/).filter(n => n && !rows.some(s => s.name === n)).forEach(add); draw(); } }, '帶入預設工序'))],
    [['儲存', async () => { await api('/workorders/' + r.id + '/steps', { lines: rows.map(s => ({ ...s, est: num(s.est, '預估工時') ?? 0 })) }); toast('已儲存'); render(); }]]).style.width = 'min(820px,95vw)';
}

/** 用料的可編輯清單（BOM 和工令用料共用）。 */
function partEditor(rows, label) {
  const ed = lineEditor([{ label, key: 'qty', type: 'num' }, { label: '單位', type: 'show', view: r => r.item.unit }, { label: '庫存', type: 'show', cls: 'n', view: r => qty(r.item.stock_q) }, { label: '替代料', type: 'el', width: 160, view: (r, changed) => itemPick(r.alt, i => { r.alt = i; changed(); }, () => { r.alt = null; changed(); }, '沒有') }, { label: '備註', key: 'note', type: 'text', width: 160 }],
    rows.map(l => ({ item: { ...l, id: l.item_id }, qty: l.qty_q, alt: l.alt_id ? { id: l.alt_id, part_no: l.alt_no } : null, note: l.note })));
  const add = (item, n, focus) => {
    if (item.nostock) return toast(item.part_no + ' 不計庫存，不能當用料', true);
    const old = ed.rows.find(r => r.item.id === item.id);
    if (old) { old.inputs.qty.focus(); return toast(item.part_no + ' 已經在清單裡'); }
    ed.add({ item, qty: n, note: '' }, focus && 'qty');
  };
  const paste = () => {
    const t = h('textarea', { rows: 10, 'aria-label': '料號與數量' });
    modal('從 Excel 貼上', [h('p', {}, '在 Excel 選「料號、數量」兩欄複製後貼在下面，一列一項。'), t], [['加入', async () => {
      const list = t.value.split('\n').map(x => x.trim()).filter(Boolean).map(x => x.split(/\t|,|\s{2,}/).map(y => y.trim())).filter(x => x[0] !== '料號');
      if (!list.length) throw new InputError('還沒有貼上內容。');
      const sum = new Map();
      for (const [p, n] of list) { const q = num(n, p + ' 的數量'); if (!(q > 0)) throw new InputError(p + ' 的數量不對。'); const k = p.toUpperCase(); sum.set(k, { p, q: r3((sum.get(k)?.q || 0) + q) }); }
      const found = new Map((await api('/items/match', { parts: [...sum.values()].map(x => x.p) })).map(i => [i.part_no.toUpperCase(), i]));
      const none = [...sum].filter(([k]) => !found.has(k)).map(([, x]) => x.p);
      if (none.length) throw new InputError('找不到這些料號，請先建立：\n' + none.slice(0, 20).join('、') + (none.length > 20 ? '…等 ' + none.length + ' 個' : ''));
      let n = 0;
      for (const [k, x] of sum) if (!ed.rows.some(r => r.item.id === found.get(k).id)) { add(found.get(k), x.q); n++; }
      toast('已加入 ' + n + ' 項' + (n < sum.size ? '，已經在清單裡的略過' : ''));
    }]]);
    t.focus();
  };
  const read = () => ed.rows.map(r => ({ itemId: r.item.id, qty: lineQty(r), altId: r.alt?.id, note: r.note }));
  return { el: [itemCombo(i => add(i, '', true)), h('br'), ed.el], paste, read, rows: ed.rows };
}

function editMaterials(r) {
  const ed = partEditor(r.materials, '需要數量（整張工令）');
  const d = modal('編輯用料：' + r.no, [h('div', { class: 'btns', style: 'margin-bottom:10px' }, btn('從 Excel 貼上', ed.paste)), ...ed.el], [['儲存', async () => { await api('/workorders/' + r.id + '/materials', { lines: ed.read() }); dirty = false; toast('已儲存'); render(); }]]);
  d.style.width = 'min(1050px,95vw)'; d.style.minHeight = '60vh';
  d.addEventListener('close', () => { dirty = false; });
}

// ---------- BOM ----------
PAGES.boms = async ([id, act], q) => {
  if (id === 'new') return bomForm(null, q.get('copy') ? await api('/boms/' + q.get('copy')) : null, q.get('item') ? await api('/items/' + q.get('item')) : null);
  if (act === 'edit') return bomForm(await api('/boms/' + id));
  if (id) return bomPage(id);
  return listPage('boms', 'BOM 用料表', [['q', '搜尋成品料號、名稱、規格'], ['old', '包含舊版本', { check: true }]], '/boms',
    rows => table([['成品料號', r => r.part_no, 'nw'], ['名稱 / 規格', itemText], ['版本', r => [r.rev, r.is_current ? [' ', tag(['使用中', 'g'])] : ''], 'nw'], ['項數', r => r.lines, 'n'], ['最後修改', r => r.updated_at.slice(0, 10) + '　' + r.user_name], ['備註', r => r.note]], rows, r => '#/boms/' + r.id, '還沒有 BOM'),
    [me.prod && link('#/boms/new', '新增 BOM', 'btn pri')]);
};

function bomForm(p, copy, item) {
  const src = p || copy;
  let prod = src ? { id: src.product_id, part_no: src.part_no } : item ? { id: item.id, part_no: item.part_no } : null;
  const ed = partEditor(src?.rows || [], '每台用量');
  const f = fields([['productId', '成品 / 半成品料號', p || copy ? { el: h('input', { value: prod.part_no, disabled: true }), get: () => prod.id } : { el: itemPick(prod, i => { prod = i; dirty = true; }, () => { prod = null; }), get: () => prod?.id }], ['rev', '版本', { def: copy ? '' : '1' }],
    !p?.is_current && ['current', '存檔後設為使用中的版本', { check: true }], ['note', '備註 / 變更原因', { wide: true }]], p ? { ...p } : { current: true });
  f.el.addEventListener('input', () => { dirty = true; });
  const save = async () => {
    const v = f.read(); if (!v.productId) throw new InputError('請選成品料號。');
    needLines(ed.rows);
    const x = await api('/boms', { id: p?.id, version: p?.version, current: true, ...v, lines: ed.read() });
    toast('BOM 已儲存'); go('#/boms/' + x.id);
  };
  return [head(p ? '修改 BOM ' + p.part_no : copy ? '新版本：' + copy.part_no : '新增 BOM', btn('從 Excel 貼上', ed.paste), me.master && btn('建立新料號', () => editItem(null, () => toast('料號已建立，可以加入了'))), btn('儲存', save, 'pri')),
    h('div', { class: 'card' }, f.el), h('p', { class: 'mute sm' }, '用料裡的半成品如果也有自己的 BOM，缺料計算會自動往下展開。改 BOM 不會影響已經開好的工令。'), h('div', { class: 'card' }, ed.el)];
}

async function bomPage(id) {
  const b = await api('/boms/' + id), deep = b.tree.some(t => t.level > 1);
  return [printHead('用料表'), head(h('span', {}, 'BOM ' + b.part_no + '　版本 ' + b.rev + ' ', h('span', { class: 'no-print' }, b.is_current ? tag(['使用中', 'g']) : tag(['舊版本', '']))), printBtn(),
    me.prod && !b.is_current && btn('改用這個版本', () => ask('切換 BOM 版本', '之後開的工令和缺料計算會用版本 ' + b.rev + '，已經開好的工令不受影響。', '改用這個版本', async () => { await api('/boms/' + id + '/use', {}); toast('已切換'); render(); })),
    me.prod && link('#/boms/new?copy=' + id, '建立新版本'), me.prod && link('#/boms/' + id + '/edit', '修改', 'btn pri')),
    h('div', { class: 'card' }, kv(['成品', h('a', { href: '#/items/' + b.product_id }, b.part_no)], ['名稱 / 規格', itemText(b)], me.cost && ['每台材料成本（估計）', '$' + money(b.cost_m)], ['最後修改', b.updated_at + '　' + b.user_name], ['備註', b.note], b.revs.length > 1 && ['其他版本', b.revs.filter(r => r.id !== b.id).map(r => [link('#/boms/' + r.id, r.rev + (r.is_current ? '（使用中）' : ''), ''), '　'])])),
    h('div', { class: 'card flush' }, table([['料號', l => h('a', { href: '#/items/' + l.item_id }, l.part_no), 'nw'], ['名稱 / 規格', itemText], ['每台用量', l => qty(l.qty_q) + ' ' + l.unit, 'n'], ['庫存', l => qty(l.stock_q), 'n no-print'], ['替代料', l => l.alt_no || ''], ['備註', l => l.note], ['', l => l.bom_id ? link('#/boms/' + l.bom_id, '看 BOM', '') : '', 'nw no-print']], b.rows)),
    deep && [h('h2', {}, '全部展開（每台）'), h('div', { class: 'card flush' }, table([['料號', t => h('span', { style: 'padding-left:' + (t.level - 1) * 22 + 'px' }, t.level > 1 ? '└ ' : '', h('a', { href: '#/items/' + t.item_id }, t.part_no)), 'nw'], ['名稱 / 規格', itemText], ['用量', t => qty(t.qty_q) + ' ' + t.unit, 'n'], me.cost && ['估計成本', t => money(t.cost_m, 2), 'n']], b.tree))]];
}

// ---------- 缺料計算 ----------
PAGES.shortage = async () => {
  const rows = await api('/shortage'), picked = new Set(), st = remembered.shortage ||= { kind: '' }, box = h('div', { class: 'card flush' });
  const count = h('span', { class: 'mute' });
  const mark = () => { count.textContent = picked.size ? '已勾選 ' + picked.size + ' 項' : ''; };
  const draw = () => {
    const list = rows.filter(r => !st.kind || (st.kind === 'make') === !!r.make);
    const all = h('input', { type: 'checkbox', 'aria-label': '全選要買的', onchange: () => { list.filter(r => !r.make).forEach(r => all.checked ? picked.add(r) : picked.delete(r)); mark(); draw2(); } });
    const draw2 = () => box.replaceChildren(table([[all, r => r.make ? (me.master ? btn('開工令', () => editOrder({ product_id: r.id, product_no: r.part_no, model: r.name, machines: r.need_q, due: r.need_date }, x => go('#/orders/' + x)), 'mini') : tag(['要生產', 'b'])) : h('input', { type: 'checkbox', checked: picked.has(r), 'aria-label': '選 ' + r.part_no, onchange: e => { e.target.checked ? picked.add(r) : picked.delete(r); mark(); } }), 'nw'], ['料號', r => h('a', { href: '#/items/' + r.id }, r.part_no), 'nw'], ['名稱 / 規格', itemText],
      ['缺', r => h('b', { class: 'red' }, qty(r.need_q) + ' ' + r.unit), 'n'], ['需求', r => qty(r.demand_q), 'n'], ['安全庫存', r => qty(r.safety_q || null), 'n'], ['庫存', r => qty(r.stock_q), 'n'], ['在途與請購 / 生產中', r => qty(r.coming_q || null), 'n'], ['要用的日期', r => r.need_date || '', 'nw'], ['最晚下單 / 開工', r => dueText(r.order_by), 'nw'],
      ['來源', r => [h('div', { class: 'sm' }, r.sources), r.alt_no && h('div', { class: 'mute sm' }, '替代料 ' + r.alt_no + '（庫存 ' + qty(r.alt_stock_q) + '）')]], ['廠商', r => r.supplier || '']], list, null, rows.length ? '沒有這一類的缺料' : '目前沒有缺料'));
    draw2();
  };
  const sel = h('select', { 'aria-label': '種類', onchange: e => { st.kind = e.target.value; draw(); } }, [['', '全部'], ['buy', '只看要買的'], ['make', '只看要做的']].map(([a, b]) => h('option', { value: a }, b)));
  sel.value = st.kind; draw();
  const req = async () => {
    if (!picked.size) throw new InputError('請先勾選要請購的項目。');
    const key = newKey();
    ask('產生請購單', '會把勾選的 ' + picked.size + ' 項開成一張請購單，送出後等採購核准。', '產生請購單', async () => {
      const x = await api('/reqs', { key, note: '缺料計算', lines: [...picked].map(r => ({ itemId: r.id, qty: r.need_q, needDate: r.need_date, note: r.sources.length > 100 ? r.sources.slice(0, 99) + '…' : r.sources })) });
      toast('請購單已送出'); go('#/reqs/' + x.id);
    });
  };
  return [head('缺料計算', count, sel, h('button', { type: 'button', onclick: render }, '重新計算'), btn('勾選的產生請購單', req, 'pri')),
    h('p', { class: 'mute sm' }, '需求＝未結案工令還沒領的料＋訂單還沒出的貨＋安全庫存；再扣掉庫存、已下單未到、請購中和生產中的數量。有 BOM 的會建議開工令，並把它要用的料一起算進來。'), box];
};

// ---------- 工令毛利 ----------
PAGES.profit = async () => {
  const set = await api('/prodset');
  const page = await listPage('profit', '工令毛利', [['q', '搜尋工令、機種、客戶、訂單'], ['state', '狀態', { options: [['', '全部'], ['open', '未結案'], ['closed', '已結案']] }]], '/profit',
    rows => {
      const has = rows.filter(r => r.income_m !== undefined), inc = has.reduce((a, r) => a + r.income_m, 0), pro = has.reduce((a, r) => a + r.profit_m, 0);
      return h('div', {}, table([['工令', r => r.no, 'nw'], ['機種', r => r.model], ['客戶', r => r.customer], ['狀態', r => tag(WO[r.state])], ['材料', r => money(r.material_m), 'n'], ['人工', r => [money(r.labor_m), r.hours_q > 0 && h('div', { class: 'mute sm' }, qty(r.hours_q) + ' 小時')], 'n'], ['外包', r => money(r.outside_m), 'n'], ['其他', r => money(r.other_m), 'n'], ['成本合計', r => h('b', {}, money(r.total_m)), 'n'],
        ['訂單金額', r => r.income_m === undefined ? '' : money(r.income_m), 'n'], ['毛利', r => r.profit_m === undefined ? '' : h('b', { class: r.profit_m < 0 ? 'red' : 'good' }, money(r.profit_m)), 'n'], ['毛利率', r => r.income_m ? money(r.profit_m / r.income_m * 100, 1) + '%' : '', 'n']], rows, r => '#/orders/' + r.id, '還沒有工令'),
        has.length > 0 && h('div', { class: 'total' }, h('span', {}, '有訂單的 ' + has.length + ' 張：收入 ' + money(inc)), h('span', {}, '成本 ' + money(inc - pro)), h('b', {}, '毛利 $' + money(pro))));
    });
  return [page[0], set.rate_m === null && h('div', { class: 'note' }, '還沒設定每小時人工成本，人工目前算 0。', me.admin ? ['請到「', h('a', { href: '#/admin/prod' }, '管理 → 生產設定'), '」填寫。'] : '請管理員到「管理 → 生產設定」填寫。'), h('p', { class: 'mute sm' }, '金額都是未稅。訂單金額＝訂單單價 × 工令台數；沒有從客戶訂單開的工令只看得到成本；做半成品的工令，成本會隨著領料算進用到它的工令。還沒結案的工令成本會繼續增加。'), ...page.slice(1)];
};

async function prodTab() {
  const s = await api('/prodset');
  const f = fields([['rate', '每小時人工成本（薪資＋勞健保＋分攤費用）', { num: true }], ['steps', '預設工序（用「、」分開）', { wide: true }]], { rate: s.rate_m ?? '', steps: s.steps });
  return h('div', { class: 'card' }, h('p', { class: 'mute' }, '工令的人工成本＝報工時數 × 每小時人工成本。改了費率，只影響之後的報工；設定費率之前報的工時，會用現在的費率算。'), f.el, h('br'), btn('儲存', async () => { const v = f.read(); await api('/prodset', { ...v, rate: v.rate || null }); toast('已儲存'); await start(); }, 'pri'));
}
