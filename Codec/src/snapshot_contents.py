"""Append-only storage for Tracker payloads, indexed by SHA-256."""

from contextlib import closing, contextmanager
import os
import sqlite3


def loose_path(root, digest):
    return root / digest[:2] / digest[2:]


class Bundle:
    def __init__(self, root, database, pack):
        self.root = root
        self.database = database
        self.pack = pack
        self.has_loose = any(path.is_dir() for path in root.iterdir())

    def store(self, digest, length, write):
        # Loose payloads from previous releases already have a durable copy.
        if self.has_loose and loose_path(self.root, digest).is_file():
            return
        inserted = self.database.execute(
            "INSERT OR IGNORE INTO payloads VALUES (?, ?, ?)", (digest, self.pack.tell(), length))
        if inserted.rowcount:
            write(self.pack)


@contextmanager
def append_bundle(root):
    root.mkdir(parents=True, exist_ok=True)
    with closing(sqlite3.connect(root / "bundle.sqlite3")) as database:
        database.execute("PRAGMA journal_mode=WAL")
        database.execute("PRAGMA synchronous=FULL")
        with database:
            database.execute("BEGIN IMMEDIATE")
            database.execute("CREATE TABLE IF NOT EXISTS payloads ("
                             "digest TEXT PRIMARY KEY, offset INTEGER NOT NULL, length INTEGER NOT NULL) WITHOUT ROWID")
            database.execute("CREATE TABLE IF NOT EXISTS pack (length INTEGER NOT NULL)")
            end = database.execute("SELECT length FROM pack").fetchone()
            if end is None:
                database.execute("INSERT INTO pack VALUES (0)")
            committed = end[0] if end else 0
            with (root / "bundle.bin").open("a+b") as pack:
                pack.seek(0, os.SEEK_END)
                if pack.tell() < committed:
                    raise OSError("Tracker bundle is shorter than its saved index.")
                if pack.tell() > committed:
                    # A cancelled or interrupted capture can leave an uncommitted tail.
                    pack.truncate(committed)
                    pack.seek(committed)
                yield Bundle(root, database, pack)
                if pack.tell() != committed:
                    pack.flush()
                    os.fsync(pack.fileno())
                    database.execute("UPDATE pack SET length = ?", (pack.tell(),))


def locate_contents(root, digests):
    locations = {}
    pending = set()
    for digest in digests:
        if not digest:
            continue
        if len(digest) != 64 or any(char not in "0123456789abcdef" for char in digest):
            raise ValueError("Invalid Tracker payload digest.")
        path = loose_path(root, digest)
        if path.is_file():
            locations[digest] = {"path": str(path), "offset": 0, "length": path.stat().st_size}
        else:
            pending.add(digest)
    index = root / "bundle.sqlite3"
    if pending and index.is_file():
        path = root / "bundle.bin"
        with closing(sqlite3.connect(index.resolve().as_uri() + "?mode=ro", uri=True)) as database:
            ranges = {}
            for digest in pending:
                row = database.execute("SELECT offset, length FROM payloads WHERE digest = ?", (digest,)).fetchone()
                if row is not None:
                    ranges[digest] = row
        if ranges:
            size = path.stat().st_size
            for digest, (offset, length) in ranges.items():
                if offset < 0 or length < 0 or offset + length > size:
                    raise OSError("Tracker payload extends outside the saved bundle.")
                locations[digest] = {"path": str(path), "offset": offset, "length": length}
    return locations
