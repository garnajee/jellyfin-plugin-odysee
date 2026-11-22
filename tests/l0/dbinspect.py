#!/usr/bin/env python3
"""L0.6: inspect parent/top-parent/ancestors of items in a jellyfin.db SNAPSHOT.
Usage: dbinspect.py <db copy> <itemIdN> [<itemIdN> ...]"""
import sqlite3
import sys
import uuid

con = sqlite3.connect(sys.argv[1])


def up(i):
    return str(uuid.UUID(i)).upper()


for item in sys.argv[2:]:
    row = con.execute(
        "select Id,Type,ParentId,TopParentId,ChannelId,ExternalId,IsFolder,DateLastRefreshed from BaseItems where upper(Id)=?",
        (up(item),)).fetchall()
    anc = con.execute("select ParentItemId from AncestorIds where upper(ItemId)=?", (up(item),)).fetchall()
    print(item, row, "ancestors:", anc)
