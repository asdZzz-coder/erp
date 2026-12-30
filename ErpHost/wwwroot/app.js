'use strict';
// ---------- 共用工具。畫面一律用 h() 建立節點，使用者輸入的文字不會被當成 HTML ----------
let me = null, dirty = false;

function h(tag, props, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') e.className = v;
    else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k in e && !['list', 'form', 'colspan'].includes(k)) e[k] = v;
    else e.setAttribute(k, v === true ? '' : v);
  }
  e.append(...kids.flat(Infinity).filter(x => x !== null && x !== undefined && x !== false));
  return e;
}

class ApiError extends Error { constructor(msg, status) { super(msg); this.status = status; } }

async function api(path, body) {
  let r;
  try {
    const raw = body instanceof Blob;
    r = await fetch('/api' + path, body === undefined ? {} : {
      method: 'POST', headers: { 'X-Erp': '1', 'Content-Type': raw ? 'application/octet-stream' : 'application/json' }, body: raw ? body : JSON.stringify(body),
    });
  } catch { throw new ApiError('連不到主機，請確認主機上的 ERP 有開著。', 0); }
  const data = await r.json().catch(() => ({}));
  if (r.status === 401 && path !== '/login' && me) { me = null; dirty = false; showLogin('登入已經過期，請重新登入。'); }
  if (!r.ok) throw new ApiError(data.error || '發生錯誤（' + r.status + '）', r.status);
  return data;
}

function toast(msg, bad) {
  const t = h('div', { class: 'toast' + (bad ? ' bad' : '') }, msg);
  document.getElementById('toasts').append(t);
  setTimeout(() => t.remove(), bad ? 8000 : 3500);
}

/** 按鈕：執行中不能再按，出錯時顯示訊息。 */
function btn(text, fn, cls) {
  const b = h('button', { type: 'button', class: cls || '' }, text);
  b.addEventListener('click', async () => {
    if (b.disabled) return;
    b.disabled = true;
    try { await fn(); } catch (e) { fail(e); } finally { b.disabled = false; }
  });
  return b;
}
function fail(e) { if (e.status !== 401) toast(e.message, true); if (!(e instanceof ApiError) && !(e instanceof InputError)) console.error(e); }

class InputError extends Error { }
/** 解析數字；全形數字和千分位逗號都可以。空白回傳 null。 */
function num(s, what) {
  s = String(s ?? '').normalize('NFKC').replace(/,/g, '').trim();
  if (s === '') return null;
  if (!/^-?\d*\.?\d+$/.test(s) && !/^-?\d+\.$/.test(s)) throw new InputError((what || '數字') + '不對：' + s);
  return Number(s);
}
const loose = s => { try { return num(s) || 0; } catch { return 0; } };
const qty = n => n === null || n === undefined ? '' : Number(n).toLocaleString('zh-TW', { maximumFractionDigits: 3 });
const money = (n, d = 0) => n === null || n === undefined ? '' : Number(n).toLocaleString('zh-TW', { maximumFractionDigits: d });
const price = n => money(n, 4);
// 相減後去掉浮點數尾差（0.30000000000000004 → 0.3）
const r3 = n => Math.round(n * 1000) / 1000;
// http 的區域網路網址不能用 crypto.randomUUID，改用 getRandomValues
const newKey = () => [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, '0')).join('');
const qs = o => { const p = new URLSearchParams(Object.entries(o).filter(([, v]) => v !== '' && v !== false && v !== null && v !== undefined).map(([k, v]) => [k, v === true ? '1' : v])).toString(); return p ? '?' + p : ''; };
const itemText = i => [i.name, i.spec].filter(Boolean).join('　');

function modal(title, body, actions, opt = {}) {
  const err = h('div', { class: 'err', role: 'alert' });
  const d = h('dialog', { class: opt.room ? 'combo-room' : '' }, h('h2', {}, title), body, err);
  const shut = () => { d.close(); d.remove(); };
  const foot = h('div', { class: 'foot' }, h('button', { type: 'button', onclick: () => shut() }, '取消'));
  for (const [text, fn, cls] of actions || []) {
    const b = h('button', { type: 'button', class: cls ?? 'pri' }, text);
    b.addEventListener('click', async () => {
      if (b.disabled) return;
      b.disabled = true; err.textContent = '';
      try { await fn(); shut(); } catch (e) { err.textContent = e.message; } finally { b.disabled = false; }
    });
    foot.append(b);
  }
  d.append(foot);
  d.addEventListener('close', () => d.remove());   // 按 Esc 關閉時
  document.body.append(d);
  d.showModal();
  return d;
}

function ask(title, text, okText, fn, cls) { modal(title, h('p', {}, text), [[okText, fn, cls]]); }
function askReason(title, label, okText, fn) {
  const i = h('input', { maxLength: 200 });
  modal(title, h('div', { class: 'form' }, h('label', { class: 'wide' }, label, i)), [[okText, () => { if (!i.value.trim()) throw new InputError('請填' + label + '。'); return fn(i.value); }, 'danger']]);
  i.focus();
}

/**
 * 可以打字搜尋的選單。fetcher(q) 回傳清單，text(x) 是選好後顯示的文字，view(x) 是清單上的樣子。
 * keep=false 時選完清空（用來連續加入物料）。
 */
function combo({ fetcher, text, view, onPick, value, keep = true, placeholder, onClear }) {
  let items = [], at = -1, timer, seq = 0, chosen = value || null;
  const input = h('input', { placeholder: placeholder || '輸入關鍵字搜尋', autocomplete: 'off', role: 'combobox', value: value ? text(value) : '' });
  const ul = h('ul', { hidden: true, role: 'listbox' });
  const box = h('div', { class: 'combo' }, input, ul);
  const close = () => { ul.hidden = true; at = -1; };
  const paint = () => {
    ul.replaceChildren(...items.map((x, i) => h('li', { class: i === at ? 'on' : '', role: 'option', onmousedown: e => { e.preventDefault(); pick(x); } }, view ? view(x) : text(x))));
    if (!items.length) ul.append(h('li', { class: 'none' }, '找不到'));
    ul.hidden = false;
    ul.children[at]?.scrollIntoView({ block: 'nearest' });
  };
  const load = async () => {
    const n = ++seq;
    try { const r = await fetcher(chosen && input.value === text(chosen) ? '' : input.value); if (n === seq && document.activeElement === input) { items = r.slice(0, 50); at = items.length ? 0 : -1; paint(); } } catch (e) { fail(e); }
  };
  const pick = x => { ++seq; close(); chosen = keep ? x : null; input.value = keep ? text(x) : ''; onPick(x); };
  input.addEventListener('input', () => { if (keep && chosen) { chosen = null; onClear?.(); } clearTimeout(timer); timer = setTimeout(load, 160); });
  input.addEventListener('focus', load);
  input.addEventListener('blur', () => { close(); clearTimeout(timer); if (keep && !chosen) input.value = ''; });
  input.addEventListener('keydown', e => {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); if (ul.hidden) return void load(); at = Math.max(0, Math.min(items.length - 1, at + (e.key === 'ArrowDown' ? 1 : -1))); paint(); }
    else if (e.key === 'Enter' && !ul.hidden && items[at]) { e.preventDefault(); pick(items[at]); }
    else if (e.key === 'Escape' && !ul.hidden) { e.preventDefault(); e.stopPropagation(); close(); }
  });
  box.focusInput = () => input.focus();
  return box;
}
const itemCombo = (onPick, placeholder) => combo({
  fetcher: q => api('/items' + qs({ q })), text: i => i.part_no, keep: false, onPick, placeholder: placeholder || '輸入料號、名稱或規格，按 Enter 加入',
  view: i => [h('b', {}, i.part_no), '　', itemText(i), h('span', { class: 'mute sm' }, i.nostock ? '　不計庫存' : '　庫存 ' + qty(i.stock_q) + ' ' + i.unit)],
});
/** 選一項物料並留在欄位裡（成品、替代料）。 */
const itemPick = (value, onPick, onClear, placeholder) => combo({
  fetcher: q => api('/items' + qs({ q })), text: i => i.part_no, value, onPick, onClear, placeholder: placeholder || '選料號',
  view: i => [h('b', {}, i.part_no), '　', itemText(i)],
});
const customerCombo = (value, onPick, onClear) => combo({ fetcher: q => api('/customers' + qs({ q })), text: s => s.name, value, onPick, onClear, placeholder: '選客戶' });
const supplierCombo = (value, onPick, onClear) => combo({ fetcher: q => api('/suppliers' + qs({ q })), text: s => s.name, value, onPick, onClear, placeholder: '選廠商' });
const orderCombo = (value, onPick, onClear, closed) => combo({
  fetcher: q => api('/workorders' + qs({ q, closed })), text: w => w.no, value, onPick, onClear, placeholder: '選工令',
  view: w => [h('b', {}, w.no), '　', [w.model, w.customer].filter(Boolean).join('　')],
});

/** 清單表格。cols：[標題, 列 → 內容, 樣式]；go：按一列要去的網址。 */
function table(cols, rows, go, empty) {
  cols = cols.filter(Boolean);
  if (!rows.length) return h('div', { class: 'empty' }, empty || '沒有資料');
  return h('table', {}, h('thead', {}, h('tr', {}, cols.map(c => h('th', { class: c[2] || '' }, c[0])))),
    h('tbody', {}, rows.map(r => {
      const tr = h('tr', { class: go ? 'go' : '' }, cols.map((c, i) => {
        const v = c[1](r);
        return h('td', { class: c[2] || '' }, go && i === 0 ? h('a', { href: go(r) }, v) : v);
      }));
      if (go) tr.addEventListener('click', e => { if (!e.target.closest('a,button,input')) location.hash = go(r); });
      return tr;
    })));
}

/** 可以編輯的明細。cols：{label, key, type: num|text|date|show|el, view, width, cls}（el 是只建立一次的自訂欄位）；row.item 是物料。 */
function lineEditor(cols, rows, { removable = true, onChange, empty } = {}) {
  cols = cols.filter(Boolean);
  const body = h('tbody'), foot = h('div', { class: 'empty' }, empty || '還沒有項目');
  const el = h('div', {}, h('table', { class: 'lines' }, h('thead', {}, h('tr', {}, h('th', {}, '料號'), h('th', {}, '名稱 / 規格'), cols.map(c => h('th', { class: c.type === 'num' || c.cls === 'n' ? 'n' : '' }, c.label)), removable && h('th'))), body), foot);
  const changed = () => { dirty = true; onChange?.(); };
  const make = row => {
    const shows = [];
    const refresh = () => shows.forEach(f => f());
    const tr = h('tr', {}, h('td', { class: 'nw' }, h('b', {}, row.item.part_no)), h('td', {}, itemText(row.item)), cols.map(c => {
      if (c.type === 'show') { const td = h('td', { class: c.cls || '' }); const f = () => td.replaceChildren(...[c.view(row)].flat().filter(x => x !== null && x !== undefined && x !== false)); shows.push(f); f(); return td; }
      if (c.type === 'el') return h('td', { style: 'min-width:' + (c.width || 150) + 'px' }, c.view(row, changed));
      const i = h('input', { type: c.type === 'date' ? 'date' : 'text', value: row[c.key] ?? '', 'aria-label': c.label + ' ' + row.item.part_no, inputMode: c.type === 'num' ? 'decimal' : undefined, style: 'width:' + (c.width || 110) + 'px' });
      i.addEventListener('input', () => { row[c.key] = i.value; refresh(); changed(); });
      row.inputs = { ...row.inputs, [c.key]: i };
      return h('td', { class: c.type === 'num' ? 'n' : '' }, i);
    }), removable && h('td', {}, h('button', { type: 'button', class: 'mini danger', onclick: () => { rows.splice(rows.indexOf(row), 1); tr.remove(); count(); changed(); } }, '移除')));
    return tr;
  };
  const count = () => { foot.hidden = rows.length > 0; };
  body.append(...rows.map(make)); count();
  return {
    el, rows,
    add(row, focus) { rows.push(row); body.append(make(row)); count(); changed(); if (focus) row.inputs?.[focus]?.focus(); },
    reset(list) { rows.splice(0, rows.length, ...list); body.replaceChildren(...rows.map(make)); count(); onChange?.(); },
  };
}

/** 欄位表單：defs 是 [key, 標題, 選項]，read() 取得所有值。 */
function fields(defs, data = {}) {
  const get = {};
  const el = h('div', { class: 'form' }, defs.filter(Boolean).map(([key, label, o = {}]) => {
    let i;
    if (o.el) { get[key] = o.get; i = o.el; }
    else if (o.check) { i = h('input', { type: 'checkbox', checked: !!data[key] }); get[key] = () => i.checked; return h('div', { class: o.wide ? 'wide' : '' }, h('label', { class: 'ck' }, i, label)); }
    else {
      const v = data[key] ?? o.def ?? '';
      if (o.area) i = h('textarea', { rows: 2, value: v });
      else if (o.options) { i = h('select', {}, o.options.map(([a, b]) => h('option', { value: a }, b))); i.value = v; }
      else i = h('input', { type: o.type || 'text', value: v, max: o.max, inputMode: o.num ? 'decimal' : undefined, autocomplete: o.auto || 'off' });
      let extra = null;
      if (o.suggest?.length) { const id = 'dl-' + key; i.setAttribute('list', id); extra = h('datalist', { id }, o.suggest.map(s => h('option', { value: s }))); }
      get[key] = () => o.num ? (num(i.value, label) ?? 0) : i.value;
      return h('label', { class: o.wide ? 'wide' : '' }, label, i, extra);
    }
    return h('label', { class: o.wide ? 'wide' : '' }, label, i);
  }));
  return { el, read: () => Object.fromEntries(Object.entries(get).map(([k, f]) => [k, f()])) };
}

// ---------- 外框與換頁 ----------
const NAV = [['', '首頁'],
  '銷售', ['quotes', '報價', () => me.price], ['sos', '客戶訂單'], ['customers', '客戶'],
  '生產', ['orders', '工令'], ['boms', 'BOM 用料表'], ['shortage', '缺料計算'], ['profit', '工令毛利', () => me.profit],
  '採購', ['reqs', '請購'], ['pos', '採購單'], ['suppliers', '廠商'],
  '庫存', ['items', '庫存物料'], ['docs', '進出庫'],
  '帳款', ['ar', '應收帳款', () => me.price], ['ap', '應付帳款', () => me.cost],
  '系統', ['admin', '管理', () => me.admin]];
/** 沒有權限的項目不顯示；底下都沒有項目的標題也不顯示。 */
const navItems = () => NAV.filter(n => typeof n === 'string' || !n[2] || n[2]()).filter((n, i, a) => typeof n !== 'string' || (a[i + 1] && typeof a[i + 1] !== 'string'));

function showLogin(msg) {
  document.querySelectorAll('dialog').forEach(d => d.close());
  const u = h('input', { autocomplete: 'username' }), p = h('input', { type: 'password', autocomplete: 'current-password' }), err = h('div', { class: 'red', role: 'alert' }, msg || '');
  const b = h('button', { class: 'pri' }, '登入');
  document.getElementById('app').replaceChildren(h('div', { class: 'login' }, h('form', {
    class: 'card', onsubmit: async e => {
      e.preventDefault(); b.disabled = true; err.textContent = '';
      try { await api('/login', { username: u.value, password: p.value }); await start(); if (me?.defaultPassword) changePassword(); } catch (x) { err.textContent = x.message; p.select(); } finally { b.disabled = false; }
    },
  }, h('h1', {}, 'ERP 系統'), h('label', {}, '帳號', u), h('label', {}, '密碼', p), err, b)));
  u.focus();
}

/** 每個人都可以改自己的密碼。 */
function changePassword() {
  const f = fields([['old', '目前的密碼', { type: 'password', auto: 'current-password', wide: true }], ['password', '新密碼（4 到 8 碼）', { type: 'password', auto: 'new-password', wide: true }], ['again', '再打一次新密碼', { type: 'password', auto: 'new-password', wide: true }]]);
  const body = me.defaultPassword ? h('div', {}, h('div', { class: 'note' }, '現在用的是預設密碼，公司裡知道的人都能用管理員登入，請先換成自己的密碼。'), f.el) : f.el;
  modal('修改密碼', body, [['儲存', async () => { const v = f.read(); if (v.password !== v.again) throw new InputError('兩次打的新密碼不一樣。'); await api('/password', v); toast('密碼已修改'); if (me.defaultPassword) { me.defaultPassword = false; document.getElementById('pw-note')?.remove(); } }]]);
}

function shell() {
  document.getElementById('app').replaceChildren(h('div', { class: 'shell' },
    h('nav', { class: 'side' }, h('div', { class: 'brand' }, 'ERP 系統', me.company.name && h('div', { class: 'mute sm' }, me.company.name)), navItems().map(n => typeof n === 'string' ? h('div', { class: 'grp' }, n) : h('a', { href: '#/' + n[0], 'data-k': n[0] }, n[1])),
      h('div', { class: 'who' }, me.display, h('br'), h('button', { class: 'mini', onclick: changePassword }, '修改密碼'),
        btn('登出', async () => { if (dirty && !confirm('還沒儲存的內容會不見，確定要登出嗎？')) return; await api('/logout', {}); me = null; dirty = false; showLogin(); }, 'mini'))),
    h('div', {}, me.defaultPassword && h('div', { id: 'pw-note', class: 'note no-print top' }, '管理員還在用預設密碼，請盡快更換。 ', btn('修改密碼', changePassword, 'mini')), h('main', { id: 'main' }))));
}

let currentHash = '', navSeq = 0;
async function route() {
  if (!me) return;
  if (location.hash === currentHash && dirty) return;
  if (dirty && !confirm('還沒儲存的內容會不見，確定要離開嗎？')) { history.replaceState(null, '', currentHash || '#/'); return; }
  dirty = false; currentHash = location.hash;
  await render();
}
async function render() {
  const n = ++navSeq;
  const [path, query] = location.hash.replace(/^#\/?/, '').split('?');
  const parts = path.split('/');
  document.querySelectorAll('.side a').forEach(a => a.classList.toggle('on', a.dataset.k === parts[0]));
  const main = document.getElementById('main');
  try {
    const page = await (PAGES[parts[0]] || PAGES[''])(parts.slice(1), new URLSearchParams(query || ''));
    if (n !== navSeq) return;   // 等資料時又換了頁
    main.replaceChildren(...[page].flat(Infinity).filter(Boolean));
    main.className = page.cls || '';
    window.scrollTo(0, 0);
  } catch (e) {
    if (n !== navSeq || e.status === 401) return;
    main.replaceChildren(h('div', { class: 'card empty' }, h('p', {}, e.message), btn('重新整理', render)));
    if (!(e instanceof ApiError)) console.error(e);
  }
}
/** 存檔後離開表單。 */
function go(hash) { dirty = false; if (location.hash === hash) render(); else location.hash = hash; }

async function start() {
  try { me = await api('/me'); } catch (e) { if (e.status === 401) return showLogin(); document.getElementById('app').replaceChildren(h('div', { class: 'login' }, h('div', { class: 'card' }, h('p', {}, e.message), btn('重試', start)))); return; }
  shell(); await render(); currentHash = location.hash;
}
window.addEventListener('hashchange', route);
window.addEventListener('beforeunload', e => { if (dirty) e.preventDefault(); });
window.addEventListener('DOMContentLoaded', start);
