"""Read the shipped, immutable image/scene dictionary a few pages at a time."""

from functools import lru_cache
from pathlib import Path
import sqlite3
from threading import local


_sessions = local()


def _connection(path):
    # Each rendering process or OCR thread owns its handle. No connection,
    # dictionary, or decoded translation list crosses a process boundary.
    if getattr(_sessions, "path", None) != path:
        conn = sqlite3.connect(path.resolve().as_uri() + "?mode=ro&immutable=1", uri=True)
        conn.execute("PRAGMA cache_size=-2048")
        _sessions.connection = conn
        _sessions.path = path
    return _sessions.connection


class Lookup:
    def __init__(self, path, table):
        if table not in ("scene", "image", "line", "pattern", "ambiguous"):
            raise ValueError(table)
        self.path = Path(path)
        self.table = table
        self.overrides = {}
        if table == "scene" and _connection(self.path).execute(
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='ambiguous'").fetchone():
            self.ambiguous = Lookup(path, "ambiguous")
        if table == "image":
            self.lines = Lookup(path, "line")
            if _connection(self.path).execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='scene'").fetchone():
                self.captions = Lookup(path, "scene")
            # Older development indexes omit the optional pattern table.
            if _connection(self.path).execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='pattern'").fetchone():
                self.patterns = Lookup(path, "pattern")

    def update(self, values):
        self.overrides.update(values)

    @lru_cache(maxsize=2048)
    def _query(self, key):
        row = _connection(self.path).execute(
            f"SELECT * FROM {self.table} WHERE source = ?", (key,)).fetchone()
        if row is None:
            return None
        return row[1:] if self.table == "line" else row[1]

    def get(self, key, default=None):
        if key in self.overrides:
            return self.overrides[key]
        value = self._query(key)
        return default if value is None else value

    def __contains__(self, key):
        return self.get(key) is not None

    def __getitem__(self, key):
        value = self.get(key)
        if value is None:
            raise KeyError(key)
        return value


def verify_index(path, expected):
    row = _connection(path).execute("SELECT memory FROM identity_info").fetchone()
    if row is None or row[0].lower() != expected.lower():
        raise ValueError("UI lookup index and translation memory do not match")
