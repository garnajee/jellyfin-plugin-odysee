#!/usr/bin/env python3
"""L0.9: compare DB columns of the children of a search folder in a jellyfin.db SNAPSHOT (copied to /tmp).
Usage: l09-dbdiff.py <db copy> <folderIdN> <comma separated visible ids (N form)>"""
import sqlite3
import sys
import uuid

db, folder, visible = sys.argv[1], sys.argv[2], set(filter(None, sys.argv[3].split(",")))
con = sqlite3.connect(db)
cols = [r[1] for r in con.execute("PRAGMA table_info(BaseItems)")]
fid = str(uuid.UUID(folder)).upper()
rows = con.execute("SELECT * FROM BaseItems WHERE upper(ParentId)=?", (fid,)).fetchall()
if not rows:
    fid = str(uuid.UUID(folder))
    rows = con.execute("SELECT * FROM BaseItems WHERE ParentId=?", (fid,)).fetchall()
print(f"children={len(rows)} visible_to_alice={len(visible)}")
diffcols = []
for i, c in enumerate(cols):
    vis = {repr(r[i]) for r in rows if uuid.UUID(str(r[cols.index('Id')])).hex in visible}
    hid = {repr(r[i]) for r in rows if uuid.UUID(str(r[cols.index('Id')])).hex not in visible}
    if vis and hid and vis.isdisjoint(hid) and len(vis) <= 3 and len(hid) <= 3:
        diffcols.append((c, sorted(vis)[:3], sorted(hid)[:3]))
for c, v, h in diffcols:
    print(f"{c}: visible={v} hidden={h}")
anc = con.execute("SELECT count(*) FROM AncestorIds a JOIN BaseItems b ON a.ItemId=b.Id WHERE upper(b.ParentId)=upper(?)", (fid,)).fetchone()
print("AncestorIds rows for children:", anc[0])
