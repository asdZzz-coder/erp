namespace Erp.Data;

/// <summary>資料表。改版時在 Steps 最後面加一段，已經上線的資料庫會從目前版本接著升級；已發佈的段落不能改。</summary>
public static class Schema
{
    private static readonly string[] Steps =
    {
        """
        CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE audit(id INTEGER PRIMARY KEY, ts TEXT NOT NULL, user_name TEXT NOT NULL, action TEXT NOT NULL, target TEXT NOT NULL, detail TEXT NOT NULL);

        CREATE TABLE users(
          id INTEGER PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE, display TEXT NOT NULL, pw_hash TEXT NOT NULL,
          is_admin INTEGER NOT NULL DEFAULT 0, is_buy INTEGER NOT NULL DEFAULT 0, is_stock INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE sessions(token_hash TEXT PRIMARY KEY, user_id INTEGER NOT NULL REFERENCES users(id), expires TEXT NOT NULL);

        CREATE TABLE suppliers(
          id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, tax_id TEXT NOT NULL DEFAULT '', contact TEXT NOT NULL DEFAULT '',
          phone TEXT NOT NULL DEFAULT '', email TEXT NOT NULL DEFAULT '', address TEXT NOT NULL DEFAULT '', terms TEXT NOT NULL DEFAULT '',
          note TEXT NOT NULL DEFAULT '', active INTEGER NOT NULL DEFAULT 1);

        CREATE TABLE items(
          id INTEGER PRIMARY KEY, part_no TEXT NOT NULL UNIQUE COLLATE NOCASE, name TEXT NOT NULL, spec TEXT NOT NULL DEFAULT '',
          unit TEXT NOT NULL DEFAULT '', category TEXT NOT NULL DEFAULT '', location TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
          supplier_id INTEGER REFERENCES suppliers(id), safety_q INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1,
          stock_q INTEGER NOT NULL DEFAULT 0 CHECK(stock_q>=0), value_m INTEGER NOT NULL DEFAULT 0 CHECK(value_m>=0),
          last_cost_m INTEGER NOT NULL DEFAULT 0);

        CREATE TABLE work_orders(
          id INTEGER PRIMARY KEY, no TEXT NOT NULL UNIQUE COLLATE NOCASE, model TEXT NOT NULL DEFAULT '', customer TEXT NOT NULL DEFAULT '',
          project TEXT NOT NULL DEFAULT '', machines INTEGER NOT NULL DEFAULT 1, due TEXT, closed INTEGER NOT NULL DEFAULT 0);

        CREATE TABLE reqs(
          id INTEGER PRIMARY KEY, no TEXT NOT NULL UNIQUE, date TEXT NOT NULL, work_order_id INTEGER REFERENCES work_orders(id),
          status TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', created_by INTEGER NOT NULL REFERENCES users(id), created_at TEXT NOT NULL,
          reviewed_by INTEGER REFERENCES users(id), reviewed_at TEXT, reason TEXT NOT NULL DEFAULT '', req_key TEXT UNIQUE);
        CREATE TABLE req_lines(
          id INTEGER PRIMARY KEY, req_id INTEGER NOT NULL REFERENCES reqs(id), item_id INTEGER NOT NULL REFERENCES items(id),
          qty_q INTEGER NOT NULL CHECK(qty_q>0), need_date TEXT, note TEXT NOT NULL DEFAULT '');

        CREATE TABLE pos(
          id INTEGER PRIMARY KEY, no TEXT NOT NULL UNIQUE, date TEXT NOT NULL, supplier_id INTEGER NOT NULL REFERENCES suppliers(id),
          expected TEXT, tax_rate INTEGER NOT NULL DEFAULT 5, status TEXT NOT NULL, terms TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
          created_by INTEGER NOT NULL REFERENCES users(id), created_at TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1, req_key TEXT UNIQUE);
        CREATE TABLE po_lines(
          id INTEGER PRIMARY KEY, po_id INTEGER NOT NULL REFERENCES pos(id), item_id INTEGER NOT NULL REFERENCES items(id),
          qty_q INTEGER NOT NULL CHECK(qty_q>0), price_m INTEGER NOT NULL CHECK(price_m>=0),
          received_q INTEGER NOT NULL DEFAULT 0 CHECK(received_q>=0 AND received_q<=qty_q),
          req_line_id INTEGER REFERENCES req_lines(id), note TEXT NOT NULL DEFAULT '');

        CREATE TABLE docs(
          id INTEGER PRIMARY KEY, no TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, date TEXT NOT NULL,
          po_id INTEGER REFERENCES pos(id), work_order_id INTEGER REFERENCES work_orders(id), replace INTEGER NOT NULL DEFAULT 0,
          ref_no TEXT NOT NULL DEFAULT '', person TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '',
          created_by INTEGER REFERENCES users(id), created_at TEXT NOT NULL,
          voided_by INTEGER REFERENCES users(id), voided_at TEXT, void_reason TEXT NOT NULL DEFAULT '', req_key TEXT UNIQUE);
        CREATE TABLE doc_lines(
          id INTEGER PRIMARY KEY, doc_id INTEGER NOT NULL REFERENCES docs(id), item_id INTEGER NOT NULL REFERENCES items(id),
          po_line_id INTEGER REFERENCES po_lines(id), qty_q INTEGER NOT NULL, rejected_q INTEGER NOT NULL DEFAULT 0,
          book_q INTEGER, counted_q INTEGER, value_m INTEGER NOT NULL DEFAULT 0, note TEXT NOT NULL DEFAULT '');

        -- 庫存異動帳：只新增、不修改也不刪除。作廢單據是再記一筆相反的
        CREATE TABLE moves(
          id INTEGER PRIMARY KEY, ts TEXT NOT NULL, date TEXT NOT NULL, doc_id INTEGER NOT NULL REFERENCES docs(id), line_id INTEGER NOT NULL REFERENCES doc_lines(id),
          item_id INTEGER NOT NULL REFERENCES items(id), qty_q INTEGER NOT NULL, value_m INTEGER NOT NULL,
          balance_q INTEGER NOT NULL, balance_m INTEGER NOT NULL, is_void INTEGER NOT NULL DEFAULT 0);
        CREATE TRIGGER moves_no_update BEFORE UPDATE ON moves BEGIN SELECT RAISE(ABORT,'庫存異動帳不能修改'); END;
        CREATE TRIGGER moves_no_delete BEFORE DELETE ON moves BEGIN SELECT RAISE(ABORT,'庫存異動帳不能刪除'); END;

        CREATE INDEX ix_moves_item ON moves(item_id,id);
        CREATE INDEX ix_doc_lines ON doc_lines(doc_id);
        CREATE INDEX ix_docs_wo ON docs(work_order_id);
        CREATE INDEX ix_docs_po ON docs(po_id);
        CREATE INDEX ix_req_lines ON req_lines(req_id);
        CREATE INDEX ix_req_lines_item ON req_lines(item_id);
        CREATE INDEX ix_po_lines ON po_lines(po_id);
        CREATE INDEX ix_po_lines_item ON po_lines(item_id);
        CREATE INDEX ix_po_lines_req ON po_lines(req_line_id);
        """,
        // 0.2.0：還在用預設密碼的帳號，登入後要提醒
        "ALTER TABLE users ADD COLUMN pw_default INTEGER NOT NULL DEFAULT 0",
    };

    public static int Latest => Steps.Length;

    public static void Migrate(Tx t)
    {
        var v = (int)t.Long("PRAGMA user_version");
        if (v > Steps.Length) throw new Oops("這份資料是用比較新版的 ERP 建立的，請先更新程式再開啟。");
        for (; v < Steps.Length; v++) t.Exec(Steps[v]);
        t.Exec($"PRAGMA user_version={Steps.Length}");
    }
}
