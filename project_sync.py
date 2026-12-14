"""Transfer only local project metadata between two desktop profiles."""
import json
import os
from pathlib import Path
import sqlite3
import sys
import time


DB = ".codex-global-state.sqlite"
PROJECTS = "local-projects"
ORDER = "project-order"
LINKS = "thread-project-assignments"
HOSTS = "thread-project-membership-host-ids"
IDS = "app-server-project-id-by-legacy-project-id-by-host"
KEYS = (PROJECTS, ORDER, LINKS, HOSTS, IDS, "sidebar-project-thread-orders",
        "project-appearances")


def read_settings(connection):
    """Limit queries to project data."""
    query = "SELECT value FROM settings WHERE scope='global' AND key=?"
    result = {}
    for key in KEYS:
        row = connection.execute(query, (key,)).fetchone()
        if row:
            result[key] = json.loads(row[0])
    return result


def combine(source, previous, source_dir, target_dir):
    """Keep target-only entries and rewrite the local host lookup key."""
    projects = source[PROJECTS]
    if not projects or any(p.get("id") != k or not p.get("rootPaths")
                           for k, p in projects.items()):
        raise ValueError("源项目为空或格式无法识别")
    result = {k: {**previous.get(k, {}), **source[k]} for k in KEYS
              if k in source and k not in (ORDER, IDS, LINKS, HOSTS)}
    order = source.get(ORDER, []) + previous.get(ORDER, []) + list(result[PROJECTS])
    result[ORDER] = list(dict.fromkeys(k for k in order if k in result[PROJECTS]))
    links = {k: v for k, v in source.get(LINKS, {}).items()
             if v.get("projectKind") == "local" and v.get("projectId") in projects}
    result[LINKS] = {**previous.get(LINKS, {}), **links}
    hosts = {k: v for k, v in source.get(HOSTS, {}).items() if v == "local"}
    result[HOSTS] = {**previous.get(HOSTS, {}), **hosts}
    mapping = source.get(IDS, {}).get("local:" + str(source_dir), {})
    if mapping:
        key = "local:" + str(target_dir)
        tables = previous.get(IDS, {})
        result[IDS] = {**tables, key: {**tables.get(key, {}), **mapping}}
    return result


def write_settings(connection, values):
    """Apply only the whitelisted keys and check them before commit."""
    sql = ("INSERT INTO settings(scope,key,value) VALUES ('global',?,?) "
           "ON CONFLICT(scope,key) DO UPDATE SET value=excluded.value")
    for key in KEYS:
        if key in values:
            connection.execute(sql, (key, json.dumps(values[key], ensure_ascii=False,
                                                     separators=(",", ":"))))
        else:
            connection.execute("DELETE FROM settings WHERE scope='global' AND key=?", (key,))
    if read_settings(connection) != values:
        raise ValueError("项目回读不一致，撤销写入")


def sync(target, restore):
    """Back up only the selected rows and keep unrelated account state private."""
    source = Path.home() / ".codex"
    base = Path(os.environ["LOCALAPPDATA"]) / "CodexSwitch"
    if target.resolve().parent.parent != base.resolve() or target.name != "codex":
        raise ValueError("账户路径不正确")
    backup = target.parent / "independent-projects.json"
    if restore and not backup.exists():
        return
    if not restore:
        with sqlite3.connect((source / DB).as_uri() + "?mode=ro", uri=True) as src:
            src.execute("BEGIN")
            original = read_settings(src)
    with sqlite3.connect((target / DB).as_uri() + "?mode=rw", uri=True) as dst:
        dst.execute("BEGIN IMMEDIATE")
        previous = read_settings(dst)
        desired = (json.loads(backup.read_text(encoding="utf-8")) if restore
                   else combine(original, previous, source, target))
        if not restore and not backup.exists():
            save_snapshot(backup, previous)
        if desired != previous:
            save_snapshot(target.parent / ("projects-%d.json" % time.time_ns()), previous)
            write_settings(dst, desired)
    if restore:
        backup.unlink()
    print(len(desired.get(PROJECTS, {})), len(desired.get(LINKS, {})))


def save_snapshot(path, data):
    """Publish a complete JSON backup atomically."""
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
    tmp.replace(path)


if __name__ == "__main__":
    try:
        sync(Path(sys.argv[1]), sys.argv[2] == "restore")
    except (OSError, sqlite3.Error, ValueError, TypeError, KeyError, AttributeError) as exc:
        sys.exit("项目同步失败：" + str(exc))
