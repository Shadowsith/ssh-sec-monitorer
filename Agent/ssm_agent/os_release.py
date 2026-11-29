"""Parses os-release files (freedesktop.org format) of hosts and images."""

from __future__ import annotations

import shlex
from typing import Any

# Paths in the order the os-release spec looks them up.
PATHS = ("/etc/os-release", "/usr/lib/os-release")


def parse(text: str) -> dict[str, Any] | None:
    """Extracts the distribution fields, e.g. pretty_name "Ubuntu 26.04 LTS".

    Returns None if the file carries no usable distribution name.
    """
    values: dict[str, str] = {}
    for line in text.splitlines():
        key, sep, raw = line.strip().partition("=")
        if not sep or key.startswith("#"):
            continue
        try:
            parts = shlex.split(raw)
        except ValueError:  # unbalanced quotes
            continue
        values[key] = parts[0] if parts else ""
    name = values.get("PRETTY_NAME") or " ".join(
        v for v in (values.get("NAME"), values.get("VERSION_ID")) if v
    )
    if not name:
        return None
    return {
        "pretty_name": name,
        "id": values.get("ID") or None,
        "version_id": values.get("VERSION_ID") or None,
        "version_codename": values.get("VERSION_CODENAME") or None,
    }
