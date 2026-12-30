'use strict';
// ---------- 銷售：客戶、報價、客戶訂單 ----------
const QUOTE = { draft: ['草稿', ''], sent: ['已送出', 'b'], won: ['已成交', 'g'], lost: ['未成交', 'r'] };
const SO = { draft: ['草稿', ''], ordered: ['已確認', 'b'], partial: ['部分出貨', 'a'], done: ['已出完', 'g'], closed: ['提前結案', ''], cancelled: ['已取消', ''] };
const soOpen = s => ['ordered', 'partial'].includes(s.status);
const soTag = s => [tag(SO[s.status]), soOpen(s) && s.due && s.due < me.today ? [' ', tag(['逾期', 'r'])] : null];
const quoteTag = q => [tag(QUOTE[q.status]), ['draft', 'sent'].includes(q.status) && q.valid_until && q.valid_until < me.today ? [' ', tag(['已過期', 'a'])] : null];
/** 還沒完成又超過今天的日期顯示紅色。 */
const dueText = (d, open = true) => d ? h('span', { class: open && d < me.today ? 'red' : '' }, d) : '';
const taxText = r => r ? '應稅 5%' : '免稅 / 零稅率';
const totals = (r, k = '_p') => h('div', { class: 'total' }, h('span', {}, '未稅 ' + money(r['sub' + k])), h('span', {}, '稅額（' + r.tax_rate + '%） ' + money(r['tax' + k])), h('b', {}, '合計 $' + money(r['total' + k])));

PAGES.customers = () => listPage('customers', '客戶', [['q', '搜尋名稱、統編、聯絡人、電話'], ['inactive', '包含停用', { check: true }]], '/customers',
  rows => table([['名稱', r => [r.name, !r.active && [' ', tag(['停用', ''])]]], ['統一編號', r => r.tax_id], ['聯絡人', r => r.contact], ['電話', r => r.phone], ['Email', r => r.email], ['收款條件', r => r.terms], ['備註', r => r.note], (me.sale || me.acct) && ['', r => btn('修改', () => editCustomer(r, render), 'mini')]], rows, null, '還沒有客戶'),
  [(me.sale || me.acct) && btn('新增客戶', () => editCustomer(null, render), 'pri')]);

function editCustomer(r, done) {
  const f = fields([['name', '名稱'], ['taxId', '統一編號'], ['contact', '聯絡人'], ['phone', '電話'], ['email', 'Email'], ['terms', '收款條件', { suggest: ['月結 30 天', '月結 60 天', '訂金 30%，尾款出貨後月結 30 天', '貨到收款'] }],
    ['address', '公司地址', { wide: true }], ['shipTo', '送貨地址（和公司地址不同時才填）', { wide: true }], ['note', '備註', { wide: true }], r && ['active', '啟用', { check: true }]], r ? { ...r, taxId: r.tax_id, shipTo: r.ship_to } : {});
  modal(r ? '修改客戶' : '新增客戶', f.el, [['儲存', async () => { const x = await api('/customers', { active: true, ...f.read(), id: r?.id }); toast('已儲存'); done(x.id); }]]);
}

PAGES.quotes = async ([id, act], q) => {
  if (id === 'new') return saleForm(true, null, q.get('copy') ? await api('/quotes/' + q.get('copy')) : null);
  if (act === 'edit') return saleForm(true, await api('/quotes/' + id));
  if (id) return quotePage(id);
  return listPage('quotes', '報價', [['q', '搜尋單號、客戶、內容'], ['status', '狀態', { options: [['', '全部狀態'], ...Object.entries(QUOTE).map(([k, v]) => [k, v[0]])] }]], '/quotes',
    rows => table([['單號', r => r.no, 'nw'], ['日期', r => r.date, 'nw'], ['客戶', r => r.customer], ['內容', r => clip(r.parts)], ['有效期限', r => r.valid_until || '', 'nw'], ['未稅金額', r => money(r.sub_p), 'n'], ['訂單', r => r.so_no || '', 'nw'], ['狀態', quoteTag]], rows, r => '#/quotes/' + r.id, '沒有報價單'),
    [me.sale && link('#/quotes/new', '新增報價', 'btn pri')]);
};

PAGES.sos = async ([id, act], q) => {
  if (id === 'new') return saleForm(false, null, q.get('copy') ? await api('/sos/' + q.get('copy')) : null);
  if (act === 'edit') return saleForm(false, await api('/sos/' + id));
  if (act === 'ship' || act === 'return') return soDocForm(await api('/sos/' + id), act === 'ship');
  if (id) return soPage(id);
  return listPage('sos', '客戶訂單', [['q', '搜尋單號、客戶、客戶單號、內容'], ['status', '狀態', { options: [['', '全部狀態'], ['open', '還沒出完'], ['overdue', '逾期未出'], ...Object.entries(SO).map(([k, v]) => [k, v[0]])] }]], '/sos',
    rows => table([['單號', r => r.no, 'nw'], ['日期', r => r.date, 'nw'], ['客戶', r => r.customer], ['客戶單號', r => r.customer_po], ['內容', r => clip(r.parts)], ['交期', r => r.due || '', 'nw'], me.price && ['未稅金額', r => money(r.sub_p), 'n'], ['狀態', soTag]], rows, r => '#/sos/' + r.id, '沒有訂單'),
    [me.sale && link('#/sos/new', '新增訂單', 'btn pri')]);
};

/** 報價單和客戶訂單共用的表單；copy 是複製來源。 */
function saleForm(isQuote, p, copy) {
  const key = newKey(), src = p || copy, name = isQuote ? '報價單' : '訂單', path = isQuote ? '/quotes' : '/sos';
  let cust = src ? { id: src.customer_id, name: src.customer } : null;
  const total = h('div', { class: 'total' });
  const ed = lineEditor([{ label: '印在單據上的說明（可不填）', key: 'descr', type: 'text', width: 240 }, { label: '數量', key: 'qty', type: 'num' }, { label: '單位', type: 'show', view: r => r.item.unit }, { label: '單價（未稅）', key: 'price', type: 'num' }, { label: '金額', type: 'show', cls: 'n', view: r => money(loose(r.qty) * loose(r.price), 2) }, { label: '備註', key: 'note', type: 'text', width: 140 }],
    src ? src.rows.map(l => ({ item: { ...l, id: l.item_id }, descr: l.descr, qty: l.qty_q, price: l.price_p, note: l.note })) : [], { onChange: () => sum() });
  const input = v => h('input', { value: v ?? '' });
  const terms = input(src?.terms), shipTo = input(src?.ship_to), contact = input(src?.contact), custBox = h('div'), tax = h('select', {}, h('option', { value: '5' }, taxText(5)), h('option', { value: '0' }, taxText(0)));
  tax.value = String(src?.tax_rate ?? 5);
  const setCust = (c, fresh) => {
    cust = c;
    if (c && fresh) { if (!terms.value) terms.value = c.terms || ''; if (!shipTo.value) shipTo.value = c.ship_to || c.address || ''; if (!contact.value) contact.value = c.contact || ''; }
    custBox.replaceChildren(customerCombo(c, x => { dirty = true; terms.value = shipTo.value = contact.value = ''; setCust(x, true); }, () => { cust = null; }));
  };
  setCust(cust);
  const sum = () => {
    const sub = Math.round(ed.rows.reduce((a, r) => a + loose(r.qty) * loose(r.price), 0) + 1e-7), t = Math.round(sub * tax.value / 100 + 1e-7);
    total.replaceChildren(h('span', {}, '未稅 ' + money(sub)), h('span', {}, '稅額 ' + money(t)), h('b', {}, '合計 $' + money(sub + t)));
  };
  tax.addEventListener('change', sum); sum();
  const el = i => ({ el: i, get: () => i.value });
  const f = fields([['customerId', '客戶', { el: custBox, get: () => cust?.id }], ['date', isQuote ? '報價日期' : '訂單日期', { type: 'date', def: me.today, max: me.today }],
    isQuote ? ['validUntil', '有效期限', { type: 'date' }] : ['due', '交期', { type: 'date' }], isQuote ? ['contact', '聯絡人', el(contact)] : ['customerPo', '客戶訂單號碼'],
    ['taxRate', '稅別', { el: tax, get: () => Number(tax.value) }], ['terms', '收款條件', { ...el(terms), wide: isQuote }], !isQuote && ['shipTo', '送貨地址', { ...el(shipTo), wide: true }], ['note', isQuote ? '備註（印在報價單上）' : '備註', { area: true, wide: true }]],
    p ? { ...p, validUntil: p.valid_until, customerPo: p.customer_po } : copy ? { note: copy.note } : {});
  f.el.addEventListener('input', () => { dirty = true; });
  const save = async then => {
    const v = f.read(); if (!v.customerId) throw new InputError('請選客戶。');
    const lines = needLines(ed.rows).map(r => ({ itemId: r.item.id, descr: r.descr, qty: lineQty(r), price: lineQty(r, 'price', '單價'), note: r.note }));
    const x = await api(path, { id: p?.id, version: p?.version, key, ...v, lines });
    dirty = false;
    try { if (then) await api(path + '/' + x.id + '/action', { action: then }); toast('已儲存'); } finally { go('#' + path + '/' + x.id); }
  };
  return [head((p ? '修改' : '新增') + name + (p ? ' ' + p.no : ''), btn('建立新客戶', () => editCustomer(null, async id => setCust((await api('/customers')).find(c => c.id === id), true))), me.master && btn('建立新料號', () => editItem(null, async id => { const i = await api('/items/' + id); ed.add({ item: i, descr: '', qty: '', price: i.price_p || '' }, 'qty'); })),
    isQuote ? btn('儲存', () => save(), 'pri') : btn('存成草稿', () => save()), !isQuote && btn('儲存並確認', () => save('confirm'), 'pri')),
    h('div', { class: 'card' }, f.el), h('div', { class: 'card' }, itemCombo(i => ed.add({ item: i, descr: '', qty: '', price: i.price_p || '' }, 'qty')), h('br'), ed.el, total)];
}

const saleLines = (rows, extra = []) => table([['項次', l => rows.indexOf(l) + 1, 'n'], ['料號', l => h('a', { href: '#/items/' + l.item_id }, l.part_no), 'nw'], ['名稱 / 規格', l => [l.descr || itemText(l), l.note && h('div', { class: 'mute sm' }, l.note)]], ['數量', l => qty(l.qty_q) + ' ' + l.unit, 'n'],
  me.price && ['單價', l => price(l.price_p), 'n'], me.price && ['金額', l => money(l.qty_q * l.price_p, 2), 'n'], ...extra], rows);

async function quotePage(id) {
  const q = await api('/quotes/' + id), c = q.customer_info, open = ['draft', 'sent'].includes(q.status);
  const act = (action, msg) => async reason => { const r = await api('/quotes/' + id + '/action', { action, reason: typeof reason === 'string' ? reason : '' }); toast(msg); if (r.so) go('#/sos/' + r.so); else render(); };
  return [printHead('報價單'), head(h('span', {}, '報價單 ' + q.no + ' ', h('span', { class: 'no-print' }, quoteTag(q))),
    me.sale && link('#/quotes/new?copy=' + id, '複製成新報價'), printBtn(), me.sale && open && link('#/quotes/' + id + '/edit', '修改'),
    me.sale && (q.status === 'lost' || (q.status === 'won' && !q.so_id)) && btn('重新開啟', act('reopen', '已重新開啟')),
    me.sale && open && btn('未成交', () => askReason('報價未成交', '未成交的原因', '標示未成交', act('lost', '已標示未成交')), 'danger'),
    me.sale && q.status === 'draft' && btn('標示已送出', act('sent', '已標示送出')),
    me.sale && open && btn('成交，建立訂單', act('won', '已建立訂單草稿'), 'pri')),
    h('div', { class: 'card' }, kv(['客戶', q.customer], ['統一編號', c.tax_id], ['聯絡人', [q.contact, c.phone].filter(Boolean).join('　')], ['客戶地址', c.address], ['報價日期', q.date], ['有效期限', q.valid_until], ['收款條件', q.terms], ['業務', q.user_name], q.so_no && ['訂單', h('a', { href: '#/sos/' + q.so_id }, q.so_no)], q.reason && ['未成交原因', q.reason])),
    h('div', { class: 'card flush' }, saleLines(q.rows), totals(q)),
    q.note && h('div', { class: 'card' }, h('b', {}, '備註'), h('div', { style: 'white-space:pre-wrap' }, q.note)), sign('報價人', '主管', '客戶簽章')];
}

async function soPage(id) {
  const s = await api('/sos/' + id), c = s.customer_info, touched = s.docs.some(d => !d.voided_at), open = soOpen(s);
  const act = (action, msg) => async reason => { await api('/sos/' + id + '/action', { action, reason: typeof reason === 'string' ? reason : '' }); toast(msg); render(); };
  const canMake = (me.sale || me.prod) && open;
  const make = l => {
    const left = l.qty_q - l.making_q;
    const f = fields([['no', '工令（留空白自動編號）'], ['qty', '台數 / 數量', { num: true }], ['due', '交期', { type: 'date' }], ['explode', '半成品直接展開成零件（不另外開半成品的工令）', { check: true, wide: true }]], { qty: left, due: s.due });
    modal('開工令：' + (l.descr || l.part_no), [f.el, h('p', { class: 'mute sm' }, '成品有 BOM 時，會自動帶入要用的料。')], [['開工令', async () => { const x = await api('/solines/' + l.id + '/make', f.read()); toast('工令已建立'); go('#/orders/' + x.id); }]]);
  };
  return [printHead('訂購確認單'), head(h('span', {}, '訂單 ' + s.no + ' ', h('span', { class: 'no-print' }, soTag(s))),
    me.sale && (s.status === 'draft' || (s.status === 'ordered' && !touched)) && btn('取消訂單', () => ask('取消訂單', '確定要取消 ' + s.no + ' 嗎？', '取消這張訂單', act('cancel', '已取消'), 'danger'), 'danger'),
    me.sale && s.status === 'ordered' && !touched && btn('退回草稿', act('draft', '已退回草稿')),
    me.sale && (s.status === 'partial' || (s.status === 'ordered' && touched)) && btn('提前結案', () => ask('提前結案', '剩下還沒出的數量不出了，確定要結案嗎？', '結案', act('close', '已結案'))),
    me.sale && open && btn('改交期', () => { const i = h('input', { type: 'date', value: s.due || '' }); modal('修改交期', h('div', { class: 'form' }, h('label', {}, '新的交期', i)), [['儲存', () => act('due', '交期已修改')(i.value)]]); }),
    me.price && s.status !== 'draft' && printBtn(), me.acct && !['draft', 'cancelled'].includes(s.status) && btn('開訂金', () => addDeposit('ar', s, render)),
    me.sale && s.status === 'draft' && link('#/sos/' + id + '/edit', '修改'), me.stock && s.rows.some(l => l.shipped_q - l.returned_q > 0) && link('#/sos/' + id + '/return', '客戶退回'),
    me.sale && s.status === 'draft' && btn('確認訂單', act('confirm', '訂單已確認'), 'pri'), me.stock && open && link('#/sos/' + id + '/ship', '出貨', 'btn pri')),
    h('div', { class: 'card' }, kv(['客戶', s.customer], ['客戶訂單號碼', s.customer_po], ['統一編號', c.tax_id], ['聯絡人', [c.contact, c.phone].filter(Boolean).join('　')], ['訂單日期', s.date], ['交期', dueText(s.due, open)], ['收款條件', s.terms], ['業務', s.user_name], ['送貨地址', s.ship_to], s.quote_no && ['報價單', me.price ? h('a', { href: '#/quotes/' + s.quote_id }, s.quote_no) : s.quote_no], ['備註', s.note])),
    h('div', { class: 'card flush' }, saleLines(s.rows, [['已出貨', l => [qty(l.shipped_q), l.returned_q > 0 && h('div', { class: 'sm mute' }, '退 ' + qty(l.returned_q))], 'n no-print'], ['庫存', l => l.nostock ? '—' : qty(l.stock_q), 'n no-print'],
      ['工令', l => [l.making_q > 0 && '已開 ' + qty(l.making_q) + ' ', canMake && l.making_q < l.qty_q && btn('開工令', () => make(l), 'mini')], 'nw no-print']]), me.price && totals(s)),
    sign('業務', '主管', '客戶簽章'),
    h('div', { class: 'no-print' }, h('div', { class: 'two' },
      h('div', { class: 'card' }, h('h2', {}, '工令'), table([['工令', w => w.no, 'nw'], ['機種', w => w.model], ['台數', w => w.machines, 'n'], ['工序', w => w.steps ? w.steps_done + ' / ' + w.steps : ''], ['狀態', w => tag(WO[w.state])]], s.orders, w => '#/orders/' + w.id, '還沒有開工令')),
      h('div', { class: 'card' }, h('h2', {}, '出貨與退回'), table([['單號', d => d.no, 'nw'], ['種類', d => [docTag(d), d.kind === 'sale_return' && d.replace ? '（待補出貨）' : '']], ['日期', d => d.date, 'nw'], ['備註', d => d.note]], s.docs, d => '#/docs/' + d.id, '還沒有出貨'))), me.price && [h('br'), billList('ar', s.bills)])];
}

/** 依訂單出貨，或客戶退回。 */
function soDocForm(s, ship) {
  const key = newKey();
  const src = s.rows.map(l => ({ item: { ...l, id: l.item_id, name: l.descr || l.name, spec: l.descr ? '' : l.spec }, soLineId: l.id, max: r3(ship ? l.qty_q - l.shipped_q : l.shipped_q - l.returned_q) })).filter(l => l.max > 0);
  if (!src.length) throw new ApiError(ship ? '這張訂單已經出完了。' : '沒有可以退的貨。');
  src.forEach(l => { l.qty = !ship ? '' : l.item.nostock ? l.max : Math.max(0, Math.min(l.max, l.item.stock_q)) || ''; });
  const ed = lineEditor([{ label: ship ? '還沒出' : '可以退', type: 'show', cls: 'n', view: r => qty(r.max) + ' ' + r.item.unit }, ship && { label: '庫存', type: 'show', cls: 'n', view: r => r.item.nostock ? '—' : h('span', { class: loose(r.qty) > r.item.stock_q ? 'red' : '' }, qty(r.item.stock_q)) }, { label: ship ? '出貨數量' : '退回數量', key: 'qty', type: 'num' }, { label: '備註', key: 'note', type: 'text', width: 200 }], src, { removable: false });
  let replace = 'true';
  const f = fields([['date', ship ? '出貨日期' : '退回日期', { type: 'date', def: me.today, max: me.today }], ['refNo', ship ? '貨運單號' : '客戶退貨單號'], ['person', '經手人'],
    !ship && s.status !== 'closed' && ['replace', '會補出貨嗎', { el: h('select', { onchange: e => { replace = e.target.value; } }, h('option', { value: 'true' }, '會補（修好或換貨後再出貨）'), h('option', { value: 'false' }, '不補（退款 / 折讓）')), get: () => replace === 'true' }], ['note', ship ? '備註' : '退回原因', { wide: true }]]);
  f.el.addEventListener('input', () => { dirty = true; });
  const save = async () => {
    const v = f.read();
    if (!ship && !v.note.trim()) throw new InputError('請填退回原因。');
    const lines = needLines(ed.rows.map(r => ({ itemId: r.item.id, soLineId: r.soLineId, qty: num(r.qty, r.item.part_no + ' 的數量') ?? 0, note: r.note })).filter(l => l.qty), '請至少填一項數量。');
    const x = await api('/docs', { key, kind: ship ? 'ship' : 'sale_return', soId: s.id, replace: false, ...v, lines });
    toast(ship ? '已出貨，庫存已扣除' : '已退回，庫存已增加'); go('#/docs/' + x.id);
  };
  return [head((ship ? '出貨　' : '客戶退回　') + s.no + '　' + s.customer, link('#/sos/' + s.id, '取消'), btn(ship ? '確認出貨' : '確認退回', save, 'pri')), ship && s.ship_to && h('p', {}, '送貨地址：' + s.ship_to), h('div', { class: 'card' }, f.el),
    !ship && h('p', { class: 'mute sm' }, '退回的數量會加回庫存。如果是壞掉不能再賣的，請再用「出料」領出並在備註寫報廢。'), h('div', { class: 'card' }, ed.el)];
}
