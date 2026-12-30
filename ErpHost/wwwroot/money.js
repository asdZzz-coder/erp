'use strict';
// ---------- 帳款：應收（ar）與應付（ap）共用同一組畫面 ----------
const SIDE = {
  ar: { k: '_p', title: '應收帳款', party: '客戶', pay: '收款', todo: '可以請款的出貨', make: '開應收帳單', order: '#/sos/', print: '請款單', invoice: '開立的發票號碼', got: '已收' },
  ap: { k: '_m', title: '應付帳款', party: '廠商', pay: '付款', todo: '可以對帳的進貨', make: '登記應付帳單', order: '#/pos/', print: '應付對帳單', invoice: '廠商的發票號碼', got: '已付' },
};
const billTag = (b, k) => b.voided_at ? tag(['已作廢', 'r']) : b['balance' + k] === 0 ? tag(['已結清', 'g']) : b.due && b.due < me.today ? tag(['逾期', 'r']) : b['paid' + k] !== 0 ? tag(['部分沖帳', 'a']) : tag(['未結清', 'b']);
PAGES.ar = (p, q) => moneyPage('ar', p, q);
PAGES.ap = (p, q) => moneyPage('ap', p, q);

async function moneyPage(side, [tab = '', id], q) {
  const s = SIDE[side], base = '#/' + side;
  if (tab === 'bill') return billPage(side, id);
  if (tab === 'new') return billForm(side, id);
  if (tab === 'pay') return payForm(side, id, Number(q.get('bill')));
  const bar = h('div', { class: 'head' }, h('h1', {}, s.title), [['', '帳單'], ['todo', s.todo], ['bal', '各' + s.party + '未結金額'], ['pays', s.pay + '紀錄']].map(([k, t]) => link(base + (k && '/' + k), t, 'btn' + (k === tab ? ' pri' : ''))));
  if (tab === 'todo') return [bar, h('div', { class: 'card flush' }, table([[s.party, r => r.name], ['項數', r => r.lines, 'n'], ['最早日期', r => r.since, 'nw'], ['未稅金額', r => money(r['amount' + s.k]), 'n'], me.acct && ['', r => link(base + '/new/' + r.id, s.make, 'btn mini'), 'nw']], await api('/billable?side=' + side), null, side === 'ar' ? '出貨都已經開帳單了' : '進貨都已經對帳了'))];
  if (tab === 'bal') return [bar, h('div', { class: 'card flush' }, table([[s.party, r => r.name], ['帳單數', r => r.bills, 'n'], ['未結金額', r => money(r['balance' + s.k], 2), 'n'], ['其中逾期', r => r['overdue' + s.k] ? h('span', { class: 'red' }, money(r['overdue' + s.k], 2)) : '', 'n'], ['最早到期日', r => dueText(r.due), 'nw'], me.acct && ['', r => link(base + '/pay/' + r.id, '登記' + s.pay, 'btn mini'), 'nw']], await api('/balances?side=' + side), null, '都結清了'))];
  if (tab === 'pays') {
    const page = await listPage(side + 'pays', '', [['q', '搜尋單號、' + s.party + '、帳單、票據號碼']], '/payments' + '?side=' + side,
      rows => table([['單號', r => r.no, 'nw'], ['日期', r => r.date, 'nw'], [s.party, r => r.party], ['方式', r => [r.method, r.ref_no && h('div', { class: 'mute sm' }, r.ref_no)]], [s.pay + '金額', r => money(r['amount' + s.k], 2), 'n'], ['手續費 / 折讓', r => money(r['fee' + s.k] || null, 2), 'n'], ['沖的帳單', r => r.bills], ['備註', r => [r.note, r.voided_at && h('div', { class: 'red sm' }, '已作廢：' + r.void_reason)]],
        me.acct && ['', r => !r.voided_at && btn('作廢', () => askReason('作廢 ' + r.no, '作廢原因', '作廢', async reason => { await api('/payments/' + r.id + '/void', { reason }); toast('已作廢'); render(); }), 'mini danger')]], rows, null, '沒有' + s.pay + '紀錄'));
    return [bar, ...page.slice(1)];
  }
  const st = remembered[side] ||= { status: 'open' };
  const page = await listPage(side, '', [['q', '搜尋帳單、' + s.party + '、發票號碼、訂單'], ['status', '狀態', { options: [['', '全部'], ['open', '未結清'], ['overdue', '逾期'], ['paid', '已結清']] }]], '/bills?side=' + side,
    rows => h('div', {}, table([['帳單', r => [r.no, r.deposit ? [' ', tag(['訂金', 'a'])] : ''], 'nw'], ['日期', r => r.date, 'nw'], [s.party, r => r.party], ['發票號碼', r => r.invoice_no, 'nw'], ['到期日', r => r.due || '', 'nw'], ['含稅金額', r => money(r['total' + s.k]), 'n'], [s.got, r => money(r['paid' + s.k] || null, 2), 'n'], ['未結', r => r.voided_at ? '' : money(r['balance' + s.k], 2), 'n'], ['狀態', r => billTag(r, s.k)]], rows, r => base + '/bill/' + r.id, st.status === 'open' ? '沒有未結清的帳單' : '沒有帳單'),
      rows.length > 0 && h('div', { class: 'total' }, h('b', {}, '未結合計 $' + money(rows.reduce((a, r) => a + (r.voided_at ? 0 : r['balance' + s.k]), 0), 2)))));
  bar.append(h('span', { class: 'sp' }), h('a', { class: 'btn', href: '/api/export/bills?side=' + side }, '匯出 Excel'));
  return [bar, ...page.slice(1)];
}

/** 訂單和採購單頁面下方的帳單清單。 */
const billList = (side, bills) => { const k = SIDE[side].k; return [h('h2', {}, '帳單'), h('div', { class: 'card flush' }, table([['帳單', b => [b.no, b.deposit ? [' ', tag(['訂金', 'a'])] : ''], 'nw'], ['日期', b => b.date, 'nw'], ['發票號碼', b => b.invoice_no], ['含稅金額', b => money(b['total' + k]), 'n'], ['未結', b => money(b['balance' + k], 2), 'n'], ['狀態', b => billTag(b, k)]], bills, b => '#/' + side + '/bill/' + b.id, '還沒有帳單'))]; };

/** 「月結 30 天」＝這個月底再加 30 天；看不懂的條件就不帶。 */
function dueFrom(terms, date) {
  const m = /月結\s*(\d+)/.exec(terms || ''); if (!m) return '';
  const [y, mo] = date.split('-').map(Number), d = new Date(Date.UTC(y, mo, Number(m[1])));
  return d.toISOString().slice(0, 10);
}

function addDeposit(side, o, done) {
  const s = SIDE[side], key = newKey(), sub = o['sub' + s.k];
  const f = fields([['amount', '訂金（未稅）', { num: true }], ['date', '日期', { type: 'date', def: me.today, max: me.today }], ['due', '到期日', { type: 'date' }], ['invoiceNo', s.invoice], ['note', '備註', { wide: true }]], { amount: Math.round(sub * 0.3) });
  modal((side === 'ar' ? '開訂金帳單：' : '登記訂金（預付款）：') + o.no, [h('p', { class: 'mute' }, '訂單未稅 ' + money(sub) + '，下面先帶 30%，可以改。稅額 ' + o.tax_rate + '% 另外加。之後開尾款帳單時再扣掉。'), f.el], [['建立', async () => { await api('/deposits', { key, side, orderId: o.id, ...f.read() }); toast('訂金帳單已建立'); done(); }]]);
}

async function billForm(side, party) {
  const s = SIDE[side], k = s.k, key = newKey(), d = await api('/billable?side=' + side + '&party=' + party);
  if (!d.lines.length && !d.deposits.length) throw new ApiError('沒有還沒開帳單的項目。');
  const picked = new Set(), extras = [], deps = new Map();
  // 稅別不同的要分開開，先選項目比較多的那一種
  const rate = h('select', {}, h('option', { value: '5' }, taxText(5)), h('option', { value: '0' }, taxText(0)));
  rate.value = d.lines.filter(l => l.tax_rate === 0).length > d.lines.length / 2 ? '0' : '5';
  const until = h('input', { type: 'date', value: me.today }), tax = h('input', { inputMode: 'decimal' }), box = h('div', { class: 'card flush' }), depBox = h('div'), exBox = h('div'), total = h('div', { class: 'total' });
  let taxTouched = false;
  const inv = h('input'), due = h('input', { type: 'date', value: dueFrom(d.party.terms, me.today) });
  const f = fields([['date', '帳單日期', { type: 'date', def: me.today, max: me.today }], ['due', '到期日' + (d.party.terms ? '（' + d.party.terms + '）' : ''), { el: due, get: () => due.value }], ['invoiceNo', s.invoice, { el: inv, get: () => inv.value }], ['taxRate', '稅別', { el: rate, get: () => Number(rate.value) }], ['tax', '稅額（和發票差幾元時可以改）', { el: tax, get: () => tax.value }], ['note', '備註', { wide: true }]]);
  f.el.addEventListener('input', () => { dirty = true; });
  f.el.querySelector('input[type=date]').addEventListener('change', e => { due.value = dueFrom(d.party.terms, e.target.value || me.today); });
  const sums = () => {
    const goods = [...picked].reduce((a, l) => a + l['amount' + k], 0), dep = [...deps.values()].reduce((a, v) => a + loose(v), 0), ex = extras.reduce((a, e) => a + loose(e.amount), 0);
    const sub = Math.sign(goods - dep + ex) * Math.round(Math.abs(goods - dep + ex) + 1e-7), t = Math.sign(sub) * Math.round(Math.abs(sub) * rate.value / 100 + 1e-7);
    if (!taxTouched) tax.value = t;
    total.replaceChildren(h('span', {}, '貨款 ' + money(goods, 2)), dep ? h('span', {}, '扣訂金 -' + money(dep, 2)) : '', ex ? h('span', {}, '其他 ' + money(ex, 2)) : '', h('span', {}, '未稅 ' + money(sub)), h('span', {}, '稅額 ' + money(loose(tax.value))), h('b', {}, '合計 $' + money(sub + loose(tax.value))));
  };
  const redo = () => { taxTouched = false; dirty = true; sums(); };
  tax.addEventListener('input', () => { taxTouched = true; sums(); });
  const draw = reset => {
    const rows = d.lines.filter(l => l.tax_rate === Number(rate.value) && (!until.value || l.date <= until.value));
    if (reset) { picked.clear(); rows.forEach(l => picked.add(l)); }
    const all = h('input', { type: 'checkbox', checked: rows.length > 0 && rows.every(l => picked.has(l)), 'aria-label': '全選', onchange: () => { rows.forEach(l => all.checked ? picked.add(l) : picked.delete(l)); draw(); redo(); } });
    box.replaceChildren(table([[all, l => h('input', { type: 'checkbox', checked: picked.has(l), 'aria-label': '選 ' + l.no + ' ' + l.part_no, onchange: e => { e.target.checked ? picked.add(l) : picked.delete(l); redo(); } }), 'nw'], ['日期', l => l.date, 'nw'], ['單號', l => [h('a', { href: '#/docs/' + l.doc_id }, l.no), l.ref_no && h('div', { class: 'mute sm' }, l.ref_no)], 'nw'], ['種類', l => KIND[l.kind]], [side === 'ar' ? '訂單' : '採購單', l => l.order_no, 'nw'], ['料號', l => l.part_no, 'nw'], ['名稱 / 規格', l => l.descr], ['數量', l => qty(l.qty_q) + ' ' + l.unit, 'n'], ['單價', l => price(l['price' + k]), 'n'], ['金額', l => h('span', { class: l['amount' + k] < 0 ? 'red' : '' }, money(l['amount' + k], 2)), 'n']], rows, null, '沒有符合的項目'));
  };
  const drawDeps = () => {
    deps.clear();
    const rows = d.deposits.filter(x => x.tax_rate === Number(rate.value)), orders = new Set([...picked].map(l => l.order_id));
    if (!rows.length) return depBox.replaceChildren();
    depBox.replaceChildren(h('div', { class: 'card' }, h('h2', {}, '扣掉已開的訂金'), table([['訂金帳單', x => x.no, 'nw'], ['日期', x => x.date, 'nw'], ['訂單', x => x.order_no, 'nw'], ['還沒扣的', x => money(x['left' + k], 2), 'n'], ['這次扣', x => {
      const i = h('input', { inputMode: 'decimal', value: orders.has(x.order_id) ? x['left' + k] : '', style: 'width:130px', 'aria-label': '這次扣 ' + x.no });
      deps.set(x.id, i.value); i.addEventListener('input', () => { deps.set(x.id, i.value); redo(); }); return i;
    }, 'n']], rows)));
  };
  const drawEx = () => exBox.replaceChildren(...extras.map(e => h('div', { class: 'btns', style: 'margin-bottom:6px' }, ...[['descr', '說明，例如運費、折讓', 300], ['amount', '金額（扣款填負數）', 170]].map(([key2, ph, w]) => { const i = h('input', { value: e[key2], placeholder: ph, 'aria-label': ph, style: 'width:' + w + 'px' }); i.addEventListener('input', () => { e[key2] = i.value; redo(); }); return i; }), h('button', { type: 'button', class: 'mini danger', onclick: () => { extras.splice(extras.indexOf(e), 1); drawEx(); redo(); } }, '移除'))), h('button', { type: 'button', class: 'mini', onclick: () => { extras.push({ descr: '', amount: '' }); drawEx(); } }, '加其他項目（運費、折讓）'));
  const all = () => { taxTouched = false; draw(true); drawDeps(); sums(); };
  rate.addEventListener('change', all); until.addEventListener('change', all);
  all(); drawEx();
  const save = async () => {
    const v = f.read();
    const x = await api('/bills', { key, side, partyId: Number(party), ...v, tax: num(v.tax, '稅額'), docLines: [...picked].map(l => l.id), deposits: [...deps].map(([id, a]) => ({ id, amount: num(a, '扣抵的訂金') ?? 0 })).filter(x => x.amount), extras: extras.filter(e => e.descr.trim() || e.amount.trim()).map(e => ({ descr: e.descr, amount: num(e.amount, '金額') ?? 0 })) });
    toast('帳單已建立'); go('#/' + side + '/bill/' + x.id);
  };
  return [head(s.make + '　' + d.party.name, link('#/' + side + '/todo', '取消'), btn('建立帳單', save, 'pri')), h('div', { class: 'card' }, f.el), h('div', { class: 'head' }, h('label', { class: 'ck' }, '只列到這一天為止的單據', until)), box, depBox, h('div', { class: 'card' }, exBox, total)];
}

async function billPage(side, id) {
  const s = SIDE[side], k = s.k, b = await api('/bills/' + id), c = b.party_info;
  if (b.side !== side) return billPage(b.side, id);
  const edit = () => {
    const f = fields([['invoiceNo', s.invoice], ['due', '到期日', { type: 'date' }], ['note', '備註', { wide: true }]], { ...b, invoiceNo: b.invoice_no });
    modal('修改帳單 ' + b.no, [f.el, h('p', { class: 'mute sm' }, '金額不能改，寫錯請作廢後重開。')], [['儲存', async () => { await api('/bills/' + id, f.read()); toast('已儲存'); render(); }]]);
  };
  const page = [printHead(s.print), head(h('span', {}, (b.deposit ? '訂金帳單 ' : '帳單 ') + b.no + ' ', h('span', { class: 'no-print' }, billTag(b, k))), me.acct && !b.voided_at && b.payments.length === 0 && btn('作廢', () => askReason('作廢 ' + b.no, '作廢原因', '作廢這張帳單', async reason => { await api('/bills/' + id + '/void', { reason }); toast('已作廢'); render(); }), 'danger'), me.acct && !b.voided_at && btn('改發票 / 到期日', edit), printBtn(),
    me.acct && !b.voided_at && b['balance' + k] !== 0 && link('#/' + side + '/pay/' + b.party_id + '?bill=' + id, '登記' + s.pay, 'btn pri')),
    b.voided_at && h('div', { class: 'note' }, '這張帳單已由 ' + b.void_user + ' 在 ' + b.voided_at + ' 作廢，原因：' + b.void_reason),
    h('div', { class: 'card' }, kv([s.party, b.party], ['統一編號', c.tax_id], ['聯絡人', [c.contact, c.phone].filter(Boolean).join('　')], ['地址', c.address], ['帳單日期', b.date], ['到期日', dueText(b.due, !b.voided_at && b['balance' + k] !== 0)], ['發票號碼', b.invoice_no], b.order_id && [side === 'ar' ? '訂單' : '採購單', h('a', { href: s.order + b.order_id }, b.order_no)], ['開單', b.user_name], ['備註', b.note])),
    h('div', { class: 'card flush lines-view' }, table([['項目', l => l.doc_id ? [h('a', { href: '#/docs/' + l.doc_id }, l.descr)] : l.descr], ['日期', l => l.doc_date || '', 'nw'], ['數量', l => l.qty_q === null ? '' : qty(l.qty_q) + ' ' + l.unit, 'n'], ['單價', l => price(l['price' + k]), 'n'], ['金額', l => money(l['amount' + k], 2), 'n']], b.rows), totals(b, k)),
    b.payments.length > 0 && [h('h2', {}, s.pay + '紀錄'), h('div', { class: 'card flush' }, table([['單號', p => p.no, 'nw'], ['日期', p => p.date, 'nw'], ['方式', p => p.method], ['票據 / 匯款號碼', p => p.ref_no], ['沖帳金額', p => money(p['amount' + k], 2), 'n']], b.payments), h('div', { class: 'total' }, h('b', {}, '還沒結清 $' + money(b['balance' + k], 2))))],
    side === 'ar' ? sign('製表', '主管', '客戶簽章') : sign('製表', '會計', '主管')];
  page.cls = b.voided_at ? 'void' : '';
  return page;
}

async function payForm(side, party, billId) {
  const s = SIDE[side], k = s.k, key = newKey(), rows = await api('/bills?side=' + side + '&status=open&party=' + party);
  if (!rows.length) throw new ApiError('沒有未結清的帳單。');
  const amounts = new Map(), total = h('div', { class: 'total' }), fee = h('input', { inputMode: 'decimal' });
  const f = fields([['date', s.pay + '日期', { type: 'date', def: me.today, max: me.today }], ['method', '方式', { options: ['匯款', '支票', '現金', '其他'].map(x => [x, x]) }], ['refNo', '票據號碼 / 匯款帳號末碼'], ['fee', '手續費、折讓（從帳款扣掉，沒有實際' + (side === 'ar' ? '收到' : '付出') + '的）', { el: fee, get: () => num(fee.value, '手續費') ?? 0 }], ['note', '備註', { wide: true }]], { method: '匯款' });
  const sums = () => { const a = [...amounts.values()].reduce((x, i) => x + loose(i.value), 0); total.replaceChildren(h('span', {}, '沖帳 ' + money(a, 2)), h('span', {}, '手續費 ' + money(loose(fee.value), 2)), h('b', {}, '實際' + s.pay + ' $' + money(a - loose(fee.value), 2))); };
  f.el.addEventListener('input', () => { dirty = true; sums(); });
  const list = table([['帳單', r => [h('a', { href: '#/' + side + '/bill/' + r.id }, r.no), r.deposit ? [' ', tag(['訂金', 'a'])] : ''], 'nw'], ['日期', r => r.date, 'nw'], ['發票號碼', r => r.invoice_no], ['到期日', r => dueText(r.due), 'nw'], ['含稅金額', r => money(r['total' + k]), 'n'], ['未結', r => money(r['balance' + k], 2), 'n'], ['這次沖', r => {
    const i = h('input', { inputMode: 'decimal', value: r.id === billId ? r['balance' + k] : '', style: 'width:140px;text-align:right', 'aria-label': '這次沖 ' + r.no });
    amounts.set(r.id, i); i.addEventListener('input', () => { dirty = true; sums(); }); return i;
  }, 'n'], ['', r => h('button', { type: 'button', class: 'mini', onclick: () => { amounts.get(r.id).value = r['balance' + k]; dirty = true; sums(); } }, '全部')]], rows);
  sums();
  const save = async () => {
    const x = await api('/payments', { key, side, partyId: Number(party), ...f.read(), lines: [...amounts].map(([id, i]) => ({ billId: id, amount: num(i.value, '沖帳金額') ?? 0 })) });
    toast('已登記' + s.pay); go('#/' + side + '/pays'); return x;
  };
  return [head('登記' + s.pay + '　' + rows[0].party, link('#/' + side + '/bal', '取消'), btn('確認' + s.pay, save, 'pri')), h('div', { class: 'card' }, f.el), h('div', { class: 'card flush' }, list, total),
    h('p', { class: 'mute sm' }, '折讓產生的負數帳單可以和其他帳單一起沖。這裡只是登記，不會真的' + (side === 'ar' ? '收款' : '匯款') + '。')];
}
