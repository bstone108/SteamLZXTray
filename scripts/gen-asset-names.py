#!/usr/bin/env python3
"""Generate src/AssetNames.g.cs and src/asset-names.h from src/AssetNames.txt."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "src" / "AssetNames.txt"

def entries():
    out = []
    for raw in SRC.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        k, v = k.strip(), v.strip()
        if not k or not v:
            raise SystemExit(f"bad AssetNames.txt line: {raw!r}")
        out.append((k, v))
    if not out:
        raise SystemExit("AssetNames.txt produced no entries")
    return out

def main():
    items = entries()
    h_lines = [
        "/* Generated from src/AssetNames.txt. Do not edit by hand; run scripts/gen-asset-names.py. */",
        "#pragma once",
        "",
    ]
    for k, v in items:
        h_lines.append(f'#define SLZX_{k} "{v}"')
    h_lines.append("")
    cs_lines = [
        "// Generated from src/AssetNames.txt. Do not edit by hand; run scripts/gen-asset-names.py.",
        "namespace SteamLZXTray;",
        "",
        "internal static class AssetNames",
        "{",
    ]
    for k, v in items:
        cs_lines.append(f'    public const string {k} = "{v}";')
    cs_lines.append("}")
    cs_lines.append("")
    (ROOT / "src" / "asset-names.h").write_text("\n".join(h_lines), encoding="utf-8")
    (ROOT / "src" / "AssetNames.g.cs").write_text("\n".join(cs_lines), encoding="utf-8")
    print("wrote src/asset-names.h and src/AssetNames.g.cs")

if __name__ == "__main__":
    main()
