'use strict';
const REQ = { pending: ['待核准', 'a'], approved: ['已核准', 'b'], rejected: ['已駁回', 'r'], cancelled: ['已取消', ''] };
const PO = { draft: ['草稿', ''], ordered: ['已下單', 'b'], partial: ['部分到貨', 'a'], done: ['已到齊', 'g'], closed: ['提前結案', ''], cancelled: ['已取消', ''] };
const KIND = { receipt: '進貨', supplier_return: '廠商退貨', issue: '出料', return: '退料', count: '盤點', opening: '期初', finish: '完工入庫', ship: '出貨', sale_return: '銷貨退回' };
const docWho = r => [r.work_order || r.supplier || r.so_no, r.so_no && r.customer].filter(Boolean).join('　');
const tag = ([t, c]) => h('span', { class: 'tag ' + c }, t);
const reqTag = r => r.status === 'approved' && r.lines > 0 && r.ordered === r.lines ? tag(['已轉採購', 'g']) : tag(REQ[r.status]);
const poTag = p => [tag(PO[p.status]), ['ordered', 'partial'].includes(p.status) && p.expected && p.expected < me.today ? [' ', tag(['逾期', 'r'])] : null];
const docTag = d => [KIND[d.kind], d.voided_at ? [' ', tag(['已作廢', 'r'])] : null];
const head = (title, ...rest) => h('div', { class: 'head' }, h('h1', {}, title), h('span', { class: 'sp' }), ...rest);
const link = (href, text, cls) => h('a', { class: cls ?? 'btn', href }, text);
const kv = (...a) => h('div', { class: 'kv' }, a.filter(Boolean).map(([k, v]) => h('div', {}, h('span', {}, k), v === '' || v === null || v === undefined ? '—' : v)));
const printHead = title => h('div', { class: 'print-only ph' }, h('b', {}, me.company.name), h('div', {}, [me.company.taxId && '統一編號 ' + me.company.taxId, me.company.phone && '電話 ' + me.company.phone, me.company.address].filter(Boolean).join('　')), h('h3', {}, title));
const sign = (...n) => h('div', { class: 'print-only' }, h('div', { class: 'sign' }, n.map(x => h('div', {}, x))));
const printBtn = () => h('button', { type: 'button', onclick: () => window.print() }, '列印');

/** 有篩選條件的清單頁：條件改變就重新讀取，並記住條件（回上一頁時還在）。 */
const remembered = {};
async function listPage(key, title, filters, path, draw, buttons = []) {
  const box = h('div', { class: 'card flush' }), st = remembered[key] ||= {};
  let seq = 0, timer;
  const load = async () => {
    const n = ++seq, rows = await api(path.includes('?') ? path + qs(st).replace('?', '&') : path + qs(st));
    if (n === seq) { box.replaceChildren(draw(rows, st)); if (rows.length >= 300) box.append(h('div', { class: 'empty sm' }, '只顯示前 ' + rows.length + ' 筆，請用搜尋縮小範圍。')); }
  };
  const again = () => load().catch(fail);
  const els = filters.map(([k, label, o = {}]) => {
    if (o.check) { const i = h('input', { type: 'checkbox', checked: !!st[k] }); i.addEventListener('change', () => { st[k] = i.checked; again(); }); return h('label', { class: 'ck' }, i, label); }
    if (o.options) { const i = h('select', { 'aria-label': label }, o.options.map(([a, b]) => h('option', { value: a }, b))); i.value = st[k] ?? ''; i.addEventListener('change', () => { st[k] = i.value; again(); }); return i; }
    const i = h('input', { type: o.type || 'search', placeholder: label, 'aria-label': label, title: label, value: st[k] ?? '' });
    i.addEventListener('input', () => { st[k] = i.value; clearTimeout(timer); timer = setTimeout(again, 200); });
    return i;
  });
  await load();
  return [head(title, ...buttons.filter(Boolean)), h('div', { class: 'head' }, els), box];
}

const PAGES = {
  // ---------- 首頁 ----------
  async ''() {
    const d = await api('/home');
    // keep：按下去之後清單要套用的篩選條件，例如 ['pos', { status: 'draft' }]
    const stat = (n, t, href, bad, keep) => h('a', { class: 'stat' + (bad && n > 0 ? ' bad' : ''), href, onclick: () => { if (keep) remembered[keep[0]] = keep[1]; } }, h('b', {}, qty(n)), h('span', {}, t));
    const poList = (rows, none) => table([['單號', r => r.no], ['廠商', r => r.supplier], ['預計到貨', r => r.expected, 'nw']], rows, r => '#/pos/' + r.id, none);
    const cards = h('div', { class: 'cards' },
      stat(d.to_ship, '還沒出完的訂單', '#/sos', false, ['sos', { status: 'open' }]), stat(d.late_so, '逾期未出貨', '#/sos', true, ['sos', { status: 'overdue' }]), stat(d.late_wo, '工令超過交期', '#/orders', true),
      stat(d.short, '低於安全庫存', '#/items', true, ['items', { low: true }]), stat(d.pending, '待核准請購', '#/reqs', false, ['reqs', { status: 'pending' }]), me.buy && stat(d.to_order, '已核准、待採購的項目', '#/pos/new?from=req'), me.buy && stat(d.drafts, '採購單草稿', '#/pos', false, ['pos', { status: 'draft' }]),
      stat(d.overdue_n, '逾期未到貨', '#/pos', true, ['pos', { status: 'overdue' }]), me.price && stat(d.ar_overdue, '逾期未收的帳單', '#/ar', true, ['ar', { status: 'overdue' }]), me.cost && stat(d.ap_overdue, '逾期未付的帳單', '#/ap', true, ['ap', { status: 'overdue' }]), me.cost && h('div', { class: 'stat' }, h('b', {}, '$' + money(d.total_m)), h('span', {}, '庫存總金額')));
    return [head('首頁', me.stock && link('#/docs/new/issue', '出料'), link('#/reqs/new', '新增請購')), cards,
      !d.items && h('div', { class: 'note' }, me.admin ? ['還沒有物料。可以到「', h('a', { href: '#/admin/import' }, '管理 → 匯入'), '」從排程表或 Excel 匯入。'] : '還沒有物料，請管理員先匯入。'),
      h('div', { class: 'two' },
        h('div', { class: 'card' }, h('h2', {}, '待出貨的訂單'), table([['單號', r => r.no, 'nw'], ['客戶', r => r.customer], ['交期', r => r.due ? h('span', { class: r.due < me.today ? 'red' : '' }, r.due) : '', 'nw']], d.shipping, r => '#/sos/' + r.id, '沒有待出貨的訂單')),
        h('div', { class: 'card' }, h('h2', {}, '逾期未到貨'), poList(d.overdue, '沒有逾期的採購單')),
        h('div', { class: 'card' }, h('h2', {}, '7 天內到貨'), poList(d.arriving, '7 天內沒有預計到貨')),
        h('div', { class: 'card' }, h('h2', {}, '低於安全庫存'), table([['料號', r => r.part_no], ['名稱 / 規格', itemText], ['庫存', r => qty(r.stock_q), 'n'], ['還缺', r => h('span', { class: 'red' }, qty(r.need_q)), 'n']], d.shorts, r => '#/items/' + r.id, '庫存都足夠')),
        h('div', { class: 'card' }, h('h2', {}, '最近的進出庫'), table([['單號', r => r.no, 'nw'], ['種類', docTag], ['日期', r => r.date, 'nw'], ['對象', docWho]], d.recent, r => '#/docs/' + r.id)))];
  },

  // ---------- 物料 ----------
  async items([id]) {
    if (id) return itemPage(id);
    const look = await api('/lookups');
    return listPage('items', '庫存物料', [['q', '搜尋料號、名稱、規格、庫位'], ['cat', '分類', { options: [['', '全部分類'], ...look.categories.map(c => [c, c])] }], ['low', '只看缺料', { check: true }], ['instock', '只看有庫存', { check: true }], ['inactive', '包含停用', { check: true }]],
      '/items', rows => table([['料號', r => r.part_no, 'nw'], ['名稱 / 規格', r => [r.name, h('div', { class: 'mute sm' }, r.spec), !r.active && tag(['停用', ''])]], ['分類', r => r.category], ['庫位', r => r.location],
        ['庫存', r => r.nostock ? h('span', { class: 'mute' }, '不計庫存') : h('span', { class: r.safety_q > 0 && r.stock_q < r.safety_q ? 'red' : '' }, qty(r.stock_q) + ' ' + r.unit), 'n'], ['在途', r => qty(r.incoming_q || null), 'n'], ['請購中', r => qty(r.requested_q || null), 'n'], ['安全庫存', r => qty(r.safety_q || null), 'n'],
        me.cost && ['平均成本', r => price(r.cost_m), 'n'], me.cost && ['庫存金額', r => money(r.value_m), 'n'], me.price && ['售價', r => price(r.price_p || null), 'n']], rows, r => '#/items/' + r.id, '找不到物料'),
      [h('a', { class: 'btn', href: '/api/export/items' }, '匯出 Excel'), me.master && btn('新增物料', () => editItem(null, x => go('#/items/' + x)), 'pri')]);
  },

  // ---------- 廠商 ----------
  async suppliers() {
    return listPage('suppliers', '廠商', [['q', '搜尋名稱、統編、聯絡人、電話'], ['inactive', '包含停用', { check: true }]], '/suppliers',
      rows => {
        const t = table([['名稱', r => [r.name, !r.active && [' ', tag(['停用', ''])]]], ['統一編號', r => r.tax_id], ['聯絡人', r => r.contact], ['電話', r => r.phone], ['Email', r => r.email], ['付款條件', r => r.terms], ['備註', r => r.note], me.buy && ['', r => btn('修改', () => editSupplier(r, render), 'mini')]], rows, null, '還沒有廠商');
        return t;
      }, [me.buy && btn('新增廠商', () => editSupplier(null, render), 'pri')]);
  },

  // ---------- 工令 ----------
  async orders([id]) {
    if (id) return orderPage(id);
    return listPage('orders', '工令', [['q', '搜尋工令、機種、客戶、案名、訂單'], ['closed', '包含已結案', { check: true }]], '/workorders',
      rows => table([['工令', r => r.no, 'nw'], ['機種', r => r.model], ['客戶', r => r.customer], ['案名', r => r.project], ['台數', r => r.machines, 'n'], ['訂單', r => r.so_no || '', 'nw'], ['交期', r => dueText(r.due, ['todo', 'doing'].includes(r.state)), 'nw'], ['進度', r => [r.steps > 0 && r.steps_done + ' / ' + r.steps, r.doing && h('div', { class: 'mute sm' }, r.doing)]], ['狀態', r => tag(WO[r.state])]], rows, r => '#/orders/' + r.id, '還沒有工令'),
      [me.master && btn('新增工令', () => editOrder(null, x => go('#/orders/' + x)), 'pri')]);
  },

  // ---------- 請購 ----------
  async reqs([id]) {
    if (id === 'new') return reqForm();
    if (id) return reqPage(id);
    return listPage('reqs', '請購', [['q', '搜尋單號、料號、請購人、工令'], ['status', '狀態', { options: [['', '全部狀態'], ...Object.entries(REQ).map(([k, v]) => [k, v[0]])] }]], '/reqs',
      rows => table([['單號', r => r.no, 'nw'], ['日期', r => r.date, 'nw'], ['請購人', r => r.user_name], ['工令', r => r.work_order || ''], ['物料', r => clip(r.parts)], ['項數', r => r.lines, 'n'], ['狀態', reqTag]], rows, r => '#/reqs/' + r.id, '沒有請購單'),
      [me.buy && link('#/pos/new?from=req', '請購轉採購單'), link('#/reqs/new', '新增請購', 'btn pri')]);
  },

  // ---------- 採購單 ----------
  async pos([id, act], q) {
    if (id === 'new') return poForm(null, q.get('from'), q.get('wo') ? await api('/workorders/' + q.get('wo')) : null);
    if (act === 'edit') return poForm(await api('/pos/' + id));
    if (act === 'receive' || act === 'return') return poDocForm(await api('/pos/' + id), act === 'receive');
    if (id) return poPage(id);
    return listPage('pos', '採購單', [['q', '搜尋單號、廠商、料號'], ['status', '狀態', { options: [['', '全部狀態'], ['open', '未到齊'], ['overdue', '逾期未到'], ...Object.entries(PO).map(([k, v]) => [k, v[0]])] }]], '/pos',
      rows => table([['單號', r => r.no, 'nw'], ['日期', r => r.date, 'nw'], ['廠商', r => r.supplier], ['物料', r => clip(r.parts)], ['預計到貨', r => r.expected || '', 'nw'], me.cost && ['未稅金額', r => money(r.sub_m), 'n'], ['狀態', poTag]], rows, r => '#/pos/' + r.id, '沒有採購單'),
      [me.buy && link('#/pos/new', '新增採購單', 'btn pri')]);
  },

  // ---------- 進出庫 ----------
  async docs([id, kind], q) {
    if (id === 'new') return docForm(kind, q.get('order'));
    if (id) return docPage(id);
    const st = remembered.docs ||= {};
    const exp = h('a', { class: 'btn', href: '/api/export/moves', onclick: () => { exp.href = '/api/export/moves' + qs({ from: st.from, to: st.to }); } }, '匯出異動明細');
    return listPage('docs', '進出庫', [['q', '搜尋單號、工令、訂單、廠商、客戶、料號'], ['kind', '種類', { options: [['', '全部種類'], ...Object.entries(KIND)] }], ['from', '開始日期', { type: 'date' }], ['to', '結束日期', { type: 'date' }]], '/docs',
      rows => table([['單號', r => r.no, 'nw'], ['種類', docTag, 'nw'], ['日期', r => r.date, 'nw'], ['對象', docWho], ['物料', r => clip(r.parts)], ['領料 / 經手人', r => r.person], ['備註', r => r.note]], rows, r => '#/docs/' + r.id, '沒有單據'),
      [exp, me.stock && link('#/docs/new/count', '盤點'), me.stock && link('#/docs/new/return', '退料'), me.stock && link('#/docs/new/issue', '出料', 'btn pri')]);
  },

  // ---------- 管理 ----------
  async admin([tab = 'users']) {
    if (!me.admin) throw new ApiError('只有管理員可以使用。', 403);
    const tabs = [['users', '帳號'], ['import', '匯入'], ['company', '公司資料'], ['prod', '生產設定'], ['audit', '操作紀錄']];
    const bar = h('div', { class: 'head' }, h('h1', {}, '管理'), tabs.map(([k, t]) => link('#/admin/' + k, t, 'btn' + (k === tab ? ' pri' : ''))));
    const body = await ({ users: usersTab, import: importTab, company: companyTab, prod: prodTab, audit: auditTab }[tab] || usersTab)();
    return [bar, ...[body].flat()];
  },
};
const clip = s => (s || '').length > 40 ? s.slice(0, 40) + '…' : s || '';

// ---------- 物料 ----------
async function itemPage(id) {
  const r = await api('/items/' + id);
  return [head(h('span', {}, r.part_no, !r.active && [' ', tag(['停用', ''])]), me.master && btn('修改', () => editItem(r, render))),
    h('div', { class: 'card' }, kv(['名稱', r.name], ['規格', r.spec], ['分類', r.category], ['庫位', r.location], ['主要廠商', r.supplier], ['採購前置天數', r.lead_days || ''], me.price && ['售價', price(r.price_p || null)], ['備註', r.note])),
    r.nostock ? h('div', { class: 'card mute' }, '這個項目不計庫存（例如加工費、維修費）。') : h('div', { class: 'card' }, kv(['庫存', h('b', { class: r.safety_q > 0 && r.stock_q < r.safety_q ? 'red' : '' }, qty(r.stock_q) + ' ' + r.unit)], ['在途（已下單未到）', qty(r.incoming_q)], ['請購中', qty(r.requested_q)], ['安全庫存', qty(r.safety_q)],
      me.cost && ['平均成本', price(r.cost_m)], me.cost && ['最近進價', price(r.last_cost_m)], me.cost && ['庫存金額', money(r.value_m)])),
    (r.boms.length > 0 || r.used_in.length > 0 || (me.prod && !r.nostock)) && h('div', { class: 'card' }, h('div', { class: 'sec' }, h('h2', {}, 'BOM'), h('span', { class: 'sp' }), me.prod && !r.nostock && link('#/boms/new?item=' + id, '建立這個料號的 BOM', 'btn mini')),
      r.boms.length > 0 && h('p', {}, '用料表：', r.boms.map(b => [link('#/boms/' + b.id, '版本 ' + b.rev + (b.is_current ? '（使用中）' : ''), ''), '　'])),
      r.used_in.length > 0 && h('p', {}, '用在：', r.used_in.map(b => [link('#/boms/' + b.id, b.part_no + ' × ' + qty(b.qty_q), ''), '　']))),
    h('h2', {}, '庫存異動（最近 200 筆）'),
    h('div', { class: 'card flush' }, table([['日期', m => m.date, 'nw'], ['單號', m => h('a', { href: '#/docs/' + m.doc_id }, m.no), 'nw'], ['種類', m => [KIND[m.kind], m.is_void ? '（作廢）' : ''].join('')], ['工令', m => m.work_order || ''], ['異動', m => (m.qty_q > 0 ? '+' : '') + qty(m.qty_q), 'n'], ['結存', m => qty(m.balance_q), 'n'], me.cost && ['金額', m => money(m.value_m, 2), 'n'], ['經手', m => m.user_name || '系統']], r.moves, null, '還沒有進出紀錄')),
    h('h2', {}, '採購紀錄'),
    h('div', { class: 'card flush' }, table([['單號', p => p.no, 'nw'], ['日期', p => p.date, 'nw'], ['廠商', p => p.supplier], ['數量', p => qty(p.qty_q), 'n'], ['已到', p => qty(p.received_q), 'n'], me.cost && ['單價', p => price(p.price_m), 'n'], ['狀態', poTag]], r.buys, p => '#/pos/' + p.id, '還沒有採購紀錄'))];
}

async function editItem(r, done) {
  const look = await api('/lookups'), P = me.price;
  let sup = r?.supplier_id ?? null;
  const f = fields([['partNo', '料號'], ['name', '名稱'], ['spec', '規格', { wide: true }], ['unit', '單位', { suggest: look.units }], ['category', '分類', { suggest: look.categories }], ['location', '庫位', { suggest: look.locations }], ['safety', '安全庫存（0 = 不提醒）', { num: true }], ['leadDays', '採購前置天數', { num: true }], P && ['price', '售價（未稅）', { num: true }],
    ['supplierId', '主要廠商', { el: supplierCombo(sup ? { id: sup, name: r.supplier } : null, s => { sup = s.id; }, () => { sup = null; }), get: () => sup }], ['note', '備註', { wide: true }], ['noStock', '不計庫存（加工費、維修費、整機等不進倉庫的項目）', { check: true, wide: true }], r && ['active', '啟用', { check: true }]],
    r ? { ...r, partNo: r.part_no, safety: r.safety_q, leadDays: r.lead_days, price: r.price_p, noStock: r.nostock } : { safety: 0, leadDays: 0, price: 0 });
  modal(r ? '修改物料' : '新增物料', [f.el, !r && h('p', { class: 'mute sm' }, '庫存數量不能直接填：用進貨、盤點或匯入期初庫存來增加，才查得到來源。')], [['儲存', async () => { const x = await api('/items', { active: true, ...f.read(), id: r?.id }); toast('已儲存'); done(x.id); }]], { room: true });
}

function editSupplier(r, done) {
  const f = fields([['name', '名稱'], ['taxId', '統一編號'], ['contact', '聯絡人'], ['phone', '電話'], ['email', 'Email'], ['terms', '付款條件', { suggest: ['月結 30 天', '月結 60 天', '貨到付款', '預付'] }], ['address', '地址', { wide: true }], ['note', '備註', { wide: true }], r && ['active', '啟用', { check: true }]], r ? { ...r, taxId: r.tax_id } : {});
  modal(r ? '修改廠商' : '新增廠商', f.el, [['儲存', async () => { const x = await api('/suppliers', { active: true, ...f.read(), id: r?.id }); toast('已儲存'); done(x.id); }]]);
}

function editOrder(r, done) {
  // r 沒有 id 時是預先帶入的內容（例如從缺料計算開工令）
  let prod = r?.product_id ?? null;
  const f = fields([['no', r?.id ? '工令' : '工令（留空白自動編號）'], ['model', '機種'], ['customer', '客戶'], ['project', '案名'], ['machines', '台數', { num: true }],
    ['productId', '成品料號（做完要入庫才選）', { el: itemPick(prod ? { id: prod, part_no: r.product_no } : null, i => { prod = i.id; }, () => { prod = null; }), get: () => prod }],
    ['start', '預計開工', { type: 'date' }], ['due', '交期', { type: 'date' }], r?.id && ['closed', '已結案（不能再出料、報工）', { check: true }]], r || { machines: 1 });
  modal(r?.id ? '修改工令' : '新增工令', [f.el, h('p', { class: 'mute sm' }, r?.id ? '改台數不會自動改用料，需要時請在工令頁按「從 BOM 重新帶入」。' : '成品有 BOM 時，會自動帶入這張工令要用的料。')], [['儲存', async () => { const x = await api('/workorders', { closed: false, ...f.read(), id: r?.id }); toast('已儲存'); done(x.id); }]], { room: true });
}

// ---------- 請購 ----------
async function addShort(ed, make) {
  const rows = (await api('/short')).filter(i => !ed.rows.some(r => r.item.id === i.id));
  if (!rows.length) return toast('沒有需要補的缺料');
  rows.forEach(i => ed.add(make(i, i.need_q)));
  toast('已加入 ' + rows.length + ' 項缺料');
}
const needLines = (rows, what) => { if (!rows.length) throw new InputError(what || '請至少加入一項物料。'); return rows; };
const lineQty = (r, k = 'qty', label = '數量') => { const n = num(r[k], r.item.part_no + ' 的' + label); if (n === null) throw new InputError(r.item.part_no + ' 還沒填' + label + '。'); return n; };

function reqForm() {
  const key = newKey(); let wo = null;
  const ed = lineEditor([{ label: '目前庫存', type: 'show', cls: 'n', view: r => qty(r.item.stock_q) + ' ' + r.item.unit }, { label: '數量', key: 'qty', type: 'num' }, { label: '需要日期', key: 'need', type: 'date', width: 150 }, { label: '備註', key: 'note', type: 'text', width: 180 }], []);
  const f = fields([['date', '日期', { type: 'date', def: me.today, max: me.today }], ['wo', '工令（可不選）', { el: orderCombo(null, w => { wo = w.id; dirty = true; }, () => { wo = null; }), get: () => wo }], ['note', '備註 / 用途', { wide: true }]]);
  f.el.addEventListener('input', () => { dirty = true; });
  const save = async () => {
    const v = f.read(), lines = needLines(ed.rows).map(r => ({ itemId: r.item.id, qty: lineQty(r), needDate: r.need, note: r.note }));
    const x = await api('/reqs', { key, date: v.date, workOrderId: v.wo, note: v.note, lines });
    toast('請購單已送出'); go('#/reqs/' + x.id);
  };
  return [head('新增請購', btn('加入缺料', () => addShort(ed, (item, q) => ({ item, qty: q }))), btn('送出', save, 'pri')), h('div', { class: 'card' }, f.el),
    h('div', { class: 'card' }, itemCombo(item => ed.add({ item, qty: '' }, 'qty')), h('br'), ed.el)];
}

async function reqPage(id) {
  const r = await api('/reqs/' + id);
  const act = (action, msg) => async reason => { await api('/reqs/' + id + '/action', { action, reason }); toast(msg); render(); };
  const open = r.rows.some(l => !l.po_no), none = r.rows.every(l => !l.po_no);
  return [head(h('span', {}, '請購單 ' + r.no + ' ', reqTag(r)),
    (me.buy || r.created_by === me.id) && ['pending', 'approved'].includes(r.status) && none && btn('取消請購', () => ask('取消請購', '確定要取消 ' + r.no + ' 嗎？', '取消這張請購單', act('cancel', '已取消'), 'danger'), 'danger'),
    me.buy && r.status === 'pending' && btn('駁回', () => askReason('駁回請購', '駁回原因', '駁回', act('reject', '已駁回')), 'danger'),
    me.buy && r.status === 'pending' && btn('核准', act('approve', '已核准'), 'pri'),
    me.buy && r.status === 'approved' && open && link('#/pos/new?from=req', '轉採購單', 'btn pri')),
    h('div', { class: 'card' }, kv(['日期', r.date], ['請購人', r.user_name], ['工令', r.work_order && h('a', { href: '#/orders/' + r.work_order_id }, r.work_order)], ['備註', r.note], r.reviewer && ['處理', r.reviewer + '　' + r.reviewed_at], r.reason && ['原因', r.reason])),
    h('div', { class: 'card flush' }, table([['料號', l => h('a', { href: '#/items/' + l.item_id }, l.part_no), 'nw'], ['名稱 / 規格', itemText], ['數量', l => qty(l.qty_q) + ' ' + l.unit, 'n'], ['目前庫存', l => qty(l.stock_q), 'n'], ['需要日期', l => l.need_date || '', 'nw'], ['採購單', l => l.po_no ? h('a', { href: '#/pos/' + l.po_id }, l.po_no) : ''], ['備註', l => l.note]], r.rows))];
}

// ---------- 採購單 ----------
function poForm(p, from, forWo) {
  const key = newKey(); let sup = p ? { id: p.supplier_id, name: p.supplier } : null;
  // 不計庫存的項目（加工費）可以指定工令，費用直接算進那張工令
  const line = (item, q, extra) => ({ item, qty: q, price: item.last_cost_m || '', wo: item.nostock && forWo ? { id: forWo.id, no: forWo.no } : null, ...extra });
  const total = h('div', { class: 'total' });
  const ed = lineEditor([{ label: '數量', key: 'qty', type: 'num' }, { label: '單位', type: 'show', view: r => r.item.unit }, { label: '單價（未稅）', key: 'price', type: 'num' }, { label: '金額', type: 'show', cls: 'n', view: r => money(loose(r.qty) * loose(r.price), 2) }, { label: '請購單', type: 'show', view: r => r.reqNo || '' }, { label: '外包工令', type: 'el', width: 130, view: (r, changed) => r.item.nostock ? orderCombo(r.wo, w => { r.wo = w; changed(); }, () => { r.wo = null; changed(); }) : '' }, { label: '備註', key: 'note', type: 'text', width: 160 }],
    p ? p.rows.map(l => ({ item: { ...l, id: l.item_id }, qty: l.qty_q, price: l.price_m, note: l.note, reqLineId: l.req_line_id, reqNo: l.req_no, wo: l.work_order_id ? { id: l.work_order_id, no: l.work_order } : null })) : [], { onChange: () => sum() });
  const supBox = h('div'), terms = h('input', { value: p?.terms ?? '' }), tax = h('select', {}, h('option', { value: '5' }, '應稅 5%'), h('option', { value: '0' }, '免稅 / 零稅率'));
  tax.value = String(p?.tax_rate ?? 5);
  const setSup = s => { sup = s; if (s && !terms.value) terms.value = s.terms || ''; supBox.replaceChildren(supplierCombo(s, x => { dirty = true; setSup(x); }, () => { sup = null; })); };
  setSup(sup);
  const sum = () => {
    const sub = Math.round(ed.rows.reduce((a, r) => a + loose(r.qty) * loose(r.price), 0) + 1e-7), t = Math.round(sub * tax.value / 100 + 1e-7);
    total.replaceChildren(h('span', {}, '未稅 ' + money(sub)), h('span', {}, '稅額 ' + money(t)), h('b', {}, '合計 $' + money(sub + t)));
  };
  tax.addEventListener('change', sum); sum();
  const f = fields([['supplier', '廠商', { el: supBox, get: () => sup?.id }], ['date', '採購日期', { type: 'date', def: me.today, max: me.today }], ['expected', '預計到貨', { type: 'date' }], ['tax', '稅別', { el: tax, get: () => Number(tax.value) }], ['terms', '付款條件', { el: terms, get: () => terms.value }], ['note', '備註', { wide: true }]], p || {});
  f.el.addEventListener('input', () => { dirty = true; });

  const fromReq = async () => {
    const all = (await api('/reqlines')).filter(l => !ed.rows.some(r => r.reqLineId === l.id));
    if (!all.length) return toast('沒有已核准、還沒採購的請購項目');
    const picked = new Set();
    const box = h('div'), only = h('input', { type: 'checkbox', checked: !!sup && all.some(l => l.supplier_id === sup.id) });
    const draw = () => {
      const rows = only.checked && sup ? all.filter(l => l.supplier_id === sup.id) : all;
      box.replaceChildren(table([['', l => { const c = h('input', { type: 'checkbox', checked: picked.has(l), 'aria-label': '選 ' + l.part_no }); c.addEventListener('change', () => c.checked ? picked.add(l) : picked.delete(l)); return c; }], ['料號', l => l.part_no, 'nw'], ['名稱 / 規格', itemText], ['數量', l => qty(l.qty_q) + ' ' + l.unit, 'n'], ['需要日期', l => l.need_date || '', 'nw'], ['主要廠商', l => l.supplier || ''], ['工令', l => l.work_order || ''], ['請購單', l => l.no, 'nw']], rows, null, '沒有這家廠商的項目'));
    };
    only.addEventListener('change', draw); draw();
    modal('選請購項目', [sup && h('label', { class: 'ck' }, only, '只看主要廠商是「' + sup.name + '」的'), box], [['加入', () => {
      if (!picked.size) throw new InputError('請勾選要採購的項目。');
      for (const l of picked) ed.add(line({ ...l, id: l.item_id }, l.qty_q, { reqLineId: l.id, reqNo: l.no, ...(l.nostock && l.work_order_id ? { wo: { id: l.work_order_id, no: l.work_order } } : {}) }));
      const first = [...picked].find(l => l.supplier_id);
      if (!sup && first) api('/suppliers' + qs({ q: first.supplier })).then(a => { const s = a.find(x => x.id === first.supplier_id); if (s && !sup) setSup(s); }).catch(fail);
    }]]).style.width = 'min(1050px,95vw)';
  };
  const save = async order => {
    const v = f.read(); if (!v.supplier) throw new InputError('請選廠商。');
    const lines = needLines(ed.rows).map(r => ({ itemId: r.item.id, qty: lineQty(r), price: lineQty(r, 'price', '單價'), reqLineId: r.reqLineId, workOrderId: r.wo?.id, note: r.note }));
    const x = await api('/pos', { id: p?.id, version: p?.version, key, supplierId: v.supplier, date: v.date, expected: v.expected, taxRate: v.tax, terms: v.terms, note: v.note, lines });
    dirty = false;
    try { if (order) await api('/pos/' + x.id + '/action', { action: 'order' }); toast(order ? '採購單已下單' : '草稿已儲存'); } finally { go('#/pos/' + x.id); }
  };
  if (from === 'req') setTimeout(() => fromReq().catch(fail));
  return [head(p ? '修改採購單 ' + p.no : '新增採購單', btn('建立新廠商', () => editSupplier(null, async id => setSup((await api('/suppliers')).find(s => s.id === id)))), btn('從請購帶入', fromReq), btn('加入缺料', () => addShort(ed, (i, q) => line(i, q))), btn('存成草稿', () => save(false)), btn('儲存並下單', () => save(true), 'pri')),
    h('div', { class: 'card' }, f.el), h('div', { class: 'card' }, itemCombo(i => ed.add(line(i, ''), 'qty')), h('br'), ed.el, total)];
}

async function poPage(id) {
  const p = await api('/pos/' + id), s = p.supplier_info, touched = p.docs.some(d => !d.voided_at);
  const act = (action, msg) => async () => { await api('/pos/' + id + '/action', { action }); toast(msg); render(); };
  const canReturn = p.rows.some(l => l.received_q - l.returned_q > 0);
  return [printHead('採購單'), head(h('span', {}, '採購單 ' + p.no + ' ', h('span', { class: 'no-print' }, poTag(p))),
    me.buy && (p.status === 'draft' || (p.status === 'ordered' && !touched)) && btn('取消採購單', () => ask('取消採購單', '確定要取消 ' + p.no + ' 嗎？帶入的請購項目會回到待採購。', '取消這張採購單', act('cancel', '已取消'), 'danger'), 'danger'),
    me.buy && p.status === 'ordered' && !touched && btn('退回草稿', act('draft', '已退回草稿')),
    me.buy && (p.status === 'partial' || (p.status === 'ordered' && touched)) && btn('提前結案', () => ask('提前結案', '剩下還沒到的數量不再等了，確定要結案嗎？', '結案', act('close', '已結案'))),
    me.cost && p.status !== 'draft' && printBtn(),
    me.acct && !['draft', 'cancelled'].includes(p.status) && btn('登記訂金', () => addDeposit('ap', p, render)),
    me.buy && p.status === 'draft' && link('#/pos/' + id + '/edit', '修改'),
    me.stock && canReturn && link('#/pos/' + id + '/return', '退貨給廠商'),
    me.buy && p.status === 'draft' && btn('下單', act('order', '已下單'), 'pri'),
    me.stock && ['ordered', 'partial'].includes(p.status) && link('#/pos/' + id + '/receive', '進貨', 'btn pri')),
    h('div', { class: 'card' }, kv(['廠商', p.supplier], ['統一編號', s.tax_id], ['聯絡人', [s.contact, s.phone].filter(Boolean).join('　')], ['廠商地址', s.address], ['採購日期', p.date], ['預計到貨', p.expected], ['付款條件', p.terms], ['採購人員', p.user_name], ['備註', p.note])),
    h('div', { class: 'card flush' }, table([['料號', l => h('a', { href: '#/items/' + l.item_id }, l.part_no), 'nw'], ['名稱 / 規格', itemText], ['數量', l => qty(l.qty_q) + ' ' + l.unit, 'n'], me.cost && ['單價', l => price(l.price_m), 'n'], me.cost && ['金額', l => money(l.qty_q * l.price_m, 2), 'n'],
      ['已到', l => [qty(l.received_q), l.returned_q > 0 && h('div', { class: 'sm mute' }, '退 ' + qty(l.returned_q))], 'n no-print'], ['請購單', l => l.req_no || '', 'nw no-print'], p.rows.some(l => l.work_order) && ['工令', l => l.work_order ? h('a', { href: '#/orders/' + l.work_order_id }, l.work_order) : '', 'nw'], ['備註', l => l.note]], p.rows),
      me.cost && h('div', { class: 'total' }, h('span', {}, '未稅 ' + money(p.sub_m)), h('span', {}, '稅額（' + p.tax_rate + '%） ' + money(p.tax_m)), h('b', {}, '合計 $' + money(p.total_m)))),
    sign('採購', '主管', '廠商簽回'),
    h('div', { class: 'no-print' }, h('h2', {}, '進貨與退貨'), h('div', { class: 'card flush' }, table([['單號', d => d.no, 'nw'], ['種類', d => [docTag(d), d.replace ? '（待補貨）' : '']], ['日期', d => d.date, 'nw'], ['廠商單號', d => d.ref_no], ['備註', d => d.note]], p.docs, d => '#/docs/' + d.id, '還沒有進貨')), me.cost && billList('ap', p.bills))];
}

/** 依採購單進貨，或退貨給廠商。 */
function poDocForm(p, receive) {
  const key = newKey();
  const src = p.rows.map(l => ({ item: { ...l, id: l.item_id }, poLineId: l.id, max: r3(receive ? l.qty_q - l.received_q : l.received_q - l.returned_q) })).filter(l => l.max > 0);
  if (!src.length) throw new ApiError(receive ? '這張採購單已經到齊了。' : '沒有可以退的貨。');
  src.forEach(l => { l.qty = receive ? l.max : ''; });
  const ed = lineEditor([{ label: receive ? '還沒到' : '可以退', type: 'show', cls: 'n', view: r => qty(r.max) + ' ' + r.item.unit }, { label: receive ? '合格入庫' : '退貨數量', key: 'qty', type: 'num' }, receive && { label: '驗收退回', key: 'rejected', type: 'num' }, { label: '備註', key: 'note', type: 'text', width: 200 }], src, { removable: false });
  let replace = 'true';
  const f = fields([['date', receive ? '進貨日期' : '退貨日期', { type: 'date', def: me.today, max: me.today }], ['refNo', receive ? '廠商送貨單號 / 發票號碼' : '廠商退貨單號'], ['person', receive ? '驗收人' : '經手人'],
    !receive && p.status !== 'closed' && ['replace', '廠商會補貨嗎', { el: h('select', { onchange: e => { replace = e.target.value; } }, h('option', { value: 'true' }, '會補貨（之後再進貨）'), h('option', { value: 'false' }, '不補貨（退款 / 折讓）')), get: () => replace === 'true' }], ['note', receive ? '備註' : '退貨原因', { wide: true }]]);
  f.el.addEventListener('input', () => { dirty = true; });
  const save = async () => {
    const v = f.read();
    if (!receive && !v.note.trim()) throw new InputError('請填退貨原因。');
    const lines = needLines(ed.rows.map(r => ({ itemId: r.item.id, poLineId: r.poLineId, qty: num(r.qty, r.item.part_no + ' 的數量') ?? 0, rejected: num(r.rejected, r.item.part_no + ' 的退回數量') ?? 0, note: r.note })).filter(l => l.qty || l.rejected), '請至少填一項數量。');
    const x = await api('/docs', { key, kind: receive ? 'receipt' : 'supplier_return', poId: p.id, replace: false, ...v, lines });
    toast(receive ? '已進貨，庫存已增加' : '已退貨，庫存已扣除'); go('#/docs/' + x.id);
  };
  return [head((receive ? '進貨　' : '退貨給廠商　') + p.no + '　' + p.supplier, link('#/pos/' + p.id, '取消'), btn(receive ? '確認進貨' : '確認退貨', save, 'pri')), h('div', { class: 'card' }, f.el),
    receive && h('p', { class: 'mute sm' }, '「合格入庫」會加到庫存；「驗收退回」是當場退給廠商的，只留紀錄、不進庫存，採購單會繼續等補貨。'), h('div', { class: 'card' }, ed.el)];
}

// ---------- 進出庫單據 ----------
async function docForm(kind, orderId) {
  if (!['issue', 'return', 'count'].includes(kind)) throw new ApiError('找不到這個頁面。');
  const key = newKey(), name = KIND[kind], isCount = kind === 'count', isReturn = kind === 'return';
  let wo = orderId ? await api('/workorders/' + orderId) : null;
  const ed = lineEditor(isCount ? [{ label: '帳上數量', type: 'show', cls: 'n', view: r => qty(r.book) + ' ' + r.item.unit }, { label: '實際數量', key: 'qty', type: 'num' }, { label: '差異', type: 'show', cls: 'n', view: r => { const s = String(r.qty ?? '').trim(); if (!s) return ''; const d = r3(loose(s) - r.book); return h('span', { class: d ? 'red' : '' }, (d > 0 ? '+' : '') + qty(d)); } }, { label: '庫位', type: 'show', view: r => r.item.location }, { label: '備註', key: 'note', type: 'text', width: 180 }]
    : [{ label: isReturn ? '已出料' : '目前庫存', type: 'show', cls: 'n', view: r => h('span', { class: loose(r.qty) > r.max ? 'red' : '' }, qty(r.max) + ' ' + r.item.unit) }, { label: isReturn ? '退料數量' : '出料數量', key: 'qty', type: 'num' }, { label: '備註', key: 'note', type: 'text', width: 200 }], [],
    { removable: !isReturn, empty: isReturn ? '請先選工令' : undefined });
  // 工令用料裡還沒領的，數量先帶入（庫存不夠的帶現有庫存）
  const loadLeft = async () => {
    if (!wo) throw new InputError('請先選工令。');
    const rows = (await api('/workorders/' + wo.id)).materials.filter(m => m.left_q > 0 && !ed.rows.some(r => r.item.id === m.item_id));
    if (!rows.length) return toast('這張工令沒有還沒領的用料');
    rows.forEach(m => ed.add({ item: { ...m, id: m.item_id }, max: m.stock_q, qty: Math.max(0, Math.min(m.left_q, m.stock_q)), note: m.stock_q < m.left_q ? '還缺 ' + qty(r3(m.left_q - m.stock_q)) + (m.alt_no ? '，替代料 ' + m.alt_no : '') : '' }));
  };
  const loadUsage = async () => { const r = await api('/workorders/' + wo.id); ed.reset(r.usage.map(u => ({ item: { ...u, id: u.item_id }, max: u.qty_q, qty: '' }))); if (!r.usage.length) toast('這張工令沒有出過料'); };
  const f = fields([['date', '日期', { type: 'date', def: me.today, max: me.today }],
    !isCount && ['wo', isReturn ? '工令' : '工令（沒有工令時請在備註寫用途）', { el: orderCombo(wo, w => { wo = w; dirty = true; if (isReturn) loadUsage().catch(fail); }, () => { wo = null; if (isReturn) ed.reset([]); }, isReturn), get: () => wo?.id }],
    ['person', isCount ? '盤點人' : isReturn ? '退料人' : '領料人'], ['note', '備註', { wide: true }]]);
  f.el.addEventListener('input', () => { dirty = true; });
  if (isReturn && wo) await loadUsage();
  const add = item => {
    if (item.nostock) return toast(item.part_no + ' 不計庫存，不能' + name, true);
    const old = ed.rows.find(r => r.item.id === item.id);
    if (old) { old.inputs.qty.focus(); old.inputs.qty.select(); return toast(item.part_no + ' 已經在清單裡'); }
    ed.add({ item, max: item.stock_q, book: item.stock_q, qty: '' }, 'qty');
  };
  const many = async () => {
    const look = await api('/lookups');
    const g = fields([['cat', '分類', { options: [['', '全部分類'], ...look.categories.map(c => [c, c])] }], ['loc', '庫位', { options: [['', '全部庫位'], ...look.locations.map(c => [c, c])] }]]);
    modal('整批加入盤點', g.el, [['加入', async () => {
      const v = g.read(), all = await api('/items' + qs({ cat: v.cat, q: v.loc }));
      const rows = all.filter(i => (!v.loc || i.location === v.loc) && !ed.rows.some(r => r.item.id === i.id));
      if (!rows.length) throw new InputError('沒有可以加入的物料。');
      rows.forEach(i => ed.add({ item: i, book: i.stock_q, qty: '' }));
      toast('已加入 ' + rows.length + ' 項' + (all.length >= 300 ? '（一次最多 300 項，請再分批）' : ''));
    }]]);
  };
  const save = async () => {
    const v = f.read();
    if (isReturn && !v.wo) throw new InputError('請選工令。');
    let rows = ed.rows;
    // 帶入時沒有庫存的項目會是 0，不出料
    rows = rows.filter(r => kind === 'issue' ? String(r.qty) !== '0' : String(r.qty ?? '').trim() !== '');
    const lines = needLines(rows, kind === 'issue' ? undefined : '請至少填一項數量。').map(r => ({ itemId: r.item.id, qty: lineQty(r), book: isCount ? r.book : undefined, note: r.note }));
    const post = async () => { const x = await api('/docs', { key, kind, date: v.date, workOrderId: v.wo, person: v.person, note: v.note, lines }); toast(name + '完成'); go('#/docs/' + x.id); };
    const blank = ed.rows.length - rows.length;
    if (isCount && blank) return ask('還有沒填的項目', '有 ' + blank + ' 項沒填實際數量，這些不會調整。確定要過帳嗎？', '過帳', post, 'pri');
    await post();
  };
  return [head(isCount ? '盤點' : name, isCount && btn('整批加入', many), kind === 'issue' && btn('帶入工令還沒領的料', loadLeft), btn(isCount ? '過帳盤點結果' : '確認' + name, save, 'pri')), h('div', { class: 'card' }, f.el),
    isCount && h('p', { class: 'mute sm' }, '填實際數到的數量，過帳後庫存會調整成這個數字。盤點期間如果有人進出料，系統會擋下來請你重新確認。'),
    h('div', { class: 'card' }, !isReturn && [itemCombo(add), h('br')], ed.el)];
}

async function docPage(id) {
  const d = await api('/docs/' + id), po = ['receipt', 'supplier_return'].includes(d.kind), count = d.kind === 'count', sale = ['ship', 'sale_return'].includes(d.kind), mine = me.stock || (d.kind === 'finish' && me.prod);
  const page = [printHead({ issue: '出料單', return: '退料單', receipt: '進貨單', supplier_return: '退貨單', count: '盤點單', opening: '期初庫存', finish: '完工入庫單', ship: '出貨單', sale_return: '銷貨退回單' }[d.kind]),
    head(h('span', {}, KIND[d.kind] + '單 ' + d.no, d.voided_at && [' ', tag(['已作廢', 'r'])]), mine && !d.voided_at && btn('作廢', () => askReason('作廢 ' + d.no, '作廢原因', '作廢並沖回庫存', async reason => { await api('/docs/' + id + '/void', { reason }); toast('已作廢，庫存已沖回'); render(); }), 'danger'), printBtn()),
    d.voided_at && h('div', { class: 'note' }, '這張單據已由 ' + d.void_user + ' 在 ' + d.voided_at + ' 作廢，原因：' + d.void_reason),
    h('div', { class: 'card' }, kv(['日期', d.date], d.work_order && ['工令', h('a', { href: '#/orders/' + d.work_order_id }, d.work_order)], d.work_order && ['機種 / 客戶', [d.model, d.customer].filter(Boolean).join('　')], po && ['採購單', h('a', { href: '#/pos/' + d.po_id }, d.po_no)], po && ['廠商', d.supplier], po && ['廠商單號', d.ref_no], d.kind === 'supplier_return' && ['補貨', d.replace ? '會補貨' : '不補貨'],
      sale && ['訂單', h('a', { href: '#/sos/' + d.so_id }, d.so_no)], sale && ['客戶', d.customer], sale && ['客戶單號', d.customer_po], sale && ['聯絡人', [d.customer_contact, d.customer_phone].filter(Boolean).join('　')], d.kind === 'ship' && ['送貨地址', d.ship_to], sale && ['貨運 / 退貨單號', d.ref_no], d.kind === 'sale_return' && ['補出貨', d.replace ? '會補出貨' : '不補（折讓）'],
      ['領料 / 經手人', d.person], ['開單', d.user_name + '　' + d.created_at], ['備註', d.note])),
    h('div', { class: 'card flush lines-view' }, table([['料號', l => h('a', { href: '#/items/' + l.item_id }, l.part_no), 'nw'], ['名稱 / 規格', l => l.descr || itemText(l)], count && ['帳上', l => qty(l.book_q), 'n'], count && ['實際', l => qty(l.counted_q), 'n'], [count ? '差異' : '數量', l => (count && l.qty_q > 0 ? '+' : '') + qty(count ? l.qty_q : Math.abs(l.qty_q)) + ' ' + l.unit, 'n'],
      d.kind === 'receipt' && ['驗收退回', l => qty(l.rejected_q || null), 'n'], ['庫位', l => l.location], me.cost && ['金額', l => money(Math.abs(l.value_m), 2), 'n no-print'], ['備註', l => l.note]], d.rows)),
    d.kind === 'issue' ? sign('製表', '發料', '領料', '主管') : po ? sign('製表', '驗收', '倉管', '主管') : d.kind === 'ship' ? sign('製表', '倉管', '客戶簽收') : sign('製表', '倉管', '主管')];
  page.cls = d.voided_at ? 'void' : '';
  return page;
}

// ---------- 管理 ----------
async function usersTab() {
  const rows = await api('/users');
  const edit = r => {
    const f = fields([['username', '帳號'], ['display', '姓名'], ['password', r ? '重設密碼（4 到 8 碼，不改就留空白）' : '密碼（4 到 8 碼）', { type: 'password', auto: 'new-password', wide: true }], ['admin', '管理員：全部功能，包含帳號和匯入', { check: true, wide: true }], ['buy', '採購：核准請購、開採購單、看得到單價與成本', { check: true, wide: true }], ['stock', '倉管：進貨、出貨、出料、退料、盤點', { check: true, wide: true }],
      ['sale', '業務：客戶、報價、訂單、從訂單開工令，看得到售價', { check: true, wide: true }], ['prod', '生管：BOM、工令、工序、完工入庫', { check: true, wide: true }], ['acct', '會計：應收應付、收款付款，看得到成本、售價與毛利', { check: true, wide: true }], r && ['active', '啟用', { check: true, wide: true }]],
      r ? { ...r, admin: r.is_admin, buy: r.is_buy, stock: r.is_stock, sale: r.is_sale, prod: r.is_prod, acct: r.is_acct } : {});
    modal(r ? '修改帳號' : '新增帳號', f.el, [['儲存', async () => { await api('/users', { active: true, ...f.read(), id: r?.id }); toast('已儲存'); if (r?.id === me.id) await start(); else render(); }]]);
  };
  return [h('div', { class: 'head' }, h('span', { class: 'mute' }, '都沒勾權限的是一般使用者：可以查庫存、開請購單、報工和回報工序進度，看不到任何金額。'), h('span', { class: 'sp' }), btn('新增帳號', () => edit(null), 'pri')),
    h('div', { class: 'card flush' }, table([['帳號', r => r.username], ['姓名', r => r.display], ['權限', r => [r.is_admin && '管理員', r.is_buy && '採購', r.is_stock && '倉管', r.is_sale && '業務', r.is_prod && '生管', r.is_acct && '會計'].filter(Boolean).join('、') || '一般'], ['狀態', r => r.active ? tag(['啟用', 'g']) : tag(['停用', ''])], ['', r => btn('修改', () => edit(r), 'mini')]], rows))];
}

function importTab() {
  const file = h('input', { type: 'file', accept: '.xlsx,.json', 'aria-label': '選檔案' }), out = h('div');
  const show = (r, done) => [h('h2', {}, done ? '匯入完成' : '預覽（還沒寫入）'), kv(['物料新增', r.items_added], ['物料更新', r.items_updated], ['期初庫存', r.openings + ' 項'], ['廠商新增', r.suppliers_added], ['工令新增', r.orders_added], ['工令更新', r.orders_updated]),
    r.warning_count > 0 && [h('h2', { style: 'margin-top:14px' }, '要注意的 ' + r.warning_count + ' 項'), h('ul', {}, r.warnings.map(w => h('li', {}, w))), r.warning_count > r.warnings.length && h('p', { class: 'mute' }, '只列出前 ' + r.warnings.length + ' 項。')]];
  const send = commit => api('/import' + (commit ? '?commit=1' : ''), new Blob([file.files[0]]));
  const preview = async () => {
    out.replaceChildren();
    if (!file.files[0]) throw new InputError('請先選檔案。');
    const r = await send(false);
    out.replaceChildren(h('div', { class: 'card' }, show(r, false), h('br'), btn('確認匯入', async () => { const x = await send(true); file.value = ''; out.replaceChildren(h('div', { class: 'card' }, show(x, true))); toast('匯入完成'); }, 'pri')));
  };
  file.addEventListener('change', () => { out.replaceChildren(); if (file.files[0]) preview().catch(fail); });
  return [h('div', { class: 'card' }, h('h2', {}, '從檔案匯入'), h('p', {}, '可以匯入三種檔案：'),
    h('ul', {}, h('li', {}, '「工作排程表」匯出的 Excel，或它的 schedule.json：帶入工令和大倉庫的物料（沒有庫存數量）。'), h('li', {}, '本程式的範本：物料、安全庫存、廠商，加上期初數量和單價。', h('a', { href: '/api/export/template' }, '下載範本')), h('li', {}, '第一列有「料號」標題的其他 Excel。')),
    h('p', { class: 'mute sm' }, '料號或工令相同的會更新，檔案裡空白的物料欄位保留原本的。選檔後先預覽，確認後才會寫入。期初數量只能給還沒有進出紀錄的物料。'), file), out];
}

function companyTab() {
  const f = fields([['name', '公司名稱'], ['taxId', '統一編號'], ['phone', '電話'], ['address', '地址', { wide: true }]], me.company);
  return h('div', { class: 'card' }, h('p', { class: 'mute' }, '印在報價單、採購單、出貨單等單據的最上面。'), f.el, h('br'), btn('儲存', async () => { const v = f.read(); await api('/company', v); toast('已儲存'); await start(); }, 'pri'));
}

async function auditTab() {
  const box = h('div', { class: 'card flush' }), q = h('input', { type: 'search', placeholder: '搜尋人員、動作、單號' }); let timer, seq = 0;
  const load = async () => { const n = ++seq, r = await api('/audit' + qs({ q: q.value })); if (n === seq) box.replaceChildren(table([['時間', a => a.ts, 'nw'], ['人員', a => a.user_name], ['動作', a => a.action, 'nw'], ['對象', a => a.target], ['內容', a => a.detail]], r)); };
  q.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => load().catch(fail), 200); });
  await load();
  return [h('div', { class: 'head' }, q), box];
}
