#!/usr/bin/env python3
"""Jellyfin 12.4 item id: new Guid(MD5(UTF-16LE(type.FullName + key))) (LibraryManager.GetNewItemIdInternal,
BaseExtensions.GetMD5). Prints the 'N' form. Verified in the L0 container: Video + "<claim>Odysee16" and
Channel + "Channel Odysee" give the real ids (EnableCaseSensitiveItemIds = true there: key NOT lower-cased).
Usage: itemid.py <TypeFullName> <key>"""
import hashlib
import sys
import uuid

type_name, key = sys.argv[1], sys.argv[2]
digest = hashlib.md5((type_name + key).encode("utf-16-le")).digest()
print(uuid.UUID(bytes_le=digest).hex)
