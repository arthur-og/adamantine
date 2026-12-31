#!/usr/bin/env python3
"""
Adamantine Versioned Benchmark Registry Analyzer & Microscope Dashboard Generator.

- Ingests ZBenchHarness `bench-report.json` runs into `benchmarks/history.json`
  grouped cleanly by `(epochId, packMode)` so Terraria/tModLoader updates create new epochs
  while preserving historical baselines.
- Generates `docs/BENCHMARK_HISTORY.md` with:
  1. Environment & Modpack Manifest (Terraria, tML, .NET, CPU, GPU, power profile, exact mod versions)
  2. Version Evolution Summary for BOTH `normal` (10 scenarios) and `journey` (4x15s = 3,600f)
  3. Full Per-Scenario Comparison Matrix (Sem Adamantine -> v0.1.0 -> ... -> v2.0-dev)
  4. Microscope Sub-Phase X-Ray (every Update & Draw subsystem vs Sem Adamantine & previous version)
  5. Automated Bottleneck Ranking & Micro-Regression Detector
  6. Spike Forensics & Per-Second Journey Timeline
"""

import argparse
import json
import os
import sys
from datetime import datetime

VERSION_ORDER = [
    "no-adamantine",
    "v0.1.0",
    "v0.1.1",
    "v0.1.2",
    "v0.1.3",
    "v0.1.4",
    "v0.1.5",
    "v0.1.6",
    "v0.2.0",
    "v0.2.1",
    "v0.2.2",
    "v2.0-dev",
    "v2.0.0",
]

DISPLAY_NAMES = {
    "no-adamantine": "Sem Adamantine (Puro)",
}

RT_FLAG_NAMES = [
    (1, "Tiles"),
    (2, "Tiles2"),
    (4, "Walls"),
    (8, "Bg"),
    (16, "Black"),
    (32, "Water"),
]


def rt_flags_str(flags: int) -> str:
    if not flags:
        return "-"
    return "+".join(name for bit, name in RT_FLAG_NAMES if flags & bit)


def target_sort_key(label: str):
    if label in VERSION_ORDER:
        return (0, VERSION_ORDER.index(label), label)
    return (1, 999, label)


def load_history(path: str) -> dict:
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    return {"schemaVersion": 1, "epochs": {}}


def save_history(path: str, data: dict):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2)


def ingest_report(history: dict, report_path: str, cpu: str, power_profile: str, pack_mode: str, run_dir: str):
    with open(report_path, "r", encoding="utf-8") as f:
        rep = json.load(f)

    epoch_id = rep["epochId"]
    epoch_key = f"{epoch_id}__{pack_mode}"
    env = dict(rep["environment"])
    env["cpu"] = cpu
    env["powerProfile"] = power_profile
    env["packMode"] = pack_mode
    env["mods"] = [m for m in env.get("mods", []) if not m.startswith("Adamantine@")]
    env["modCount"] = len(env["mods"])

    epochs = history.setdefault("epochs", {})
    epoch = epochs.setdefault(
        epoch_key,
        {
            "epochKey": epoch_key,
            "epochId": epoch_id,
            "packMode": pack_mode,
            "environment": env,
            "updatedAt": rep["timestamp"],
            "targets": {},
        },
    )
    epoch["environment"] = env
    epoch["updatedAt"] = rep["timestamp"]

    label = rep["target"]["label"]
    target_entry = epoch["targets"].setdefault(
        label,
        {
            "label": label,
            "adamantineInstalled": rep["target"]["adamantineInstalled"],
            "adamantineVersion": rep["target"]["adamantineVersion"],
            "gitCommit": rep["target"]["gitCommit"],
            "suites": {},
        },
    )
    target_entry["adamantineInstalled"] = rep["target"]["adamantineInstalled"]
    target_entry["adamantineVersion"] = rep["target"]["adamantineVersion"]
    target_entry["gitCommit"] = rep["target"]["gitCommit"]
    target_entry["timestamp"] = rep["timestamp"]
    target_entry["runDir"] = os.path.relpath(run_dir, os.path.dirname(os.path.dirname(report_path))) if run_dir else ""

    # Group scenarios by suite and upsert
    by_suite = {}
    for sc in rep["scenarios"]:
        by_suite.setdefault(sc["suite"], []).append(sc)

    for suite_name, sc_list in by_suite.items():
        target_entry["suites"][suite_name] = {
            "timestamp": rep["timestamp"],
            "scenarios": sc_list,
        }


def suite_summary(scenarios: list) -> dict:
    if not scenarios:
        return {}
    n = len(scenarios)
    avg_work = sum(s["work"]["totalMs"] for s in scenarios) / n
    avg_upd = sum(s["work"]["updAvgMs"] for s in scenarios) / n
    avg_draw = sum(s["work"]["drawAvgMs"] for s in scenarios) / n
    avg_fps = sum(s["frametime"]["fps"] for s in scenarios) / n
    avg_1low = sum(s["frametime"]["fps1Low"] for s in scenarios) / n
    avg_p99 = sum(s["frametime"]["p99Ms"] for s in scenarios) / n
    max_dt = max(s["frametime"]["maxMs"] for s in scenarios)
    avg_jitter = sum(s["frametime"]["jitterMs"] for s in scenarios) / n
    spk16 = sum(s["frametime"]["spikes16"] for s in scenarios)
    spk25 = sum(s["frametime"]["spikes25"] for s in scenarios)
    spk33 = sum(s["frametime"]["spikes33"] for s in scenarios)
    avg_alloc = sum(s["memory"]["allocKbF"] for s in scenarios) / n
    gc0 = sum(s["memory"]["gc0"] for s in scenarios)
    gc1 = sum(s["memory"]["gc1"] for s in scenarios)
    gc2 = sum(s["memory"]["gc2"] for s in scenarios)
    peak_rss = max(s["memory"]["peakRssMb"] for s in scenarios)
    rt_rebuilds = sum(s["drawPhases"]["rtRebuilds"] for s in scenarios)
    total_frames = sum(s["measureFrames"] for s in scenarios)
    return {
        "count": n,
        "totalFrames": total_frames,
        "workMs": avg_work,
        "updMs": avg_upd,
        "drawMs": avg_draw,
        "fps": avg_fps,
        "fps1Low": avg_1low,
        "p99Ms": avg_p99,
        "maxMs": max_dt,
        "jitterMs": avg_jitter,
        "spk16": spk16,
        "spk25": spk25,
        "spk33": spk33,
        "allocKbF": avg_alloc,
        "gc0": gc0,
        "gc1": gc1,
        "gc2": gc2,
        "peakRssMb": peak_rss,
        "rtRebuilds": rt_rebuilds,
    }


def extract_phases(scenarios: list) -> dict:
    if not scenarios:
        return {}
    n = len(scenarios)
    upd_keys = ["worldGen", "players", "npcs", "projs", "dusts", "gores", "items"]
    draw_keys = [
        "lightBlur", "lightScan", "sceneMetrics",
        "renderTiles", "renderTiles2", "renderWalls", "renderBg", "renderBlack", "renderWater",
        "drawBlack", "liquidPrep",
        "drawNpcs", "drawProjs", "drawDust", "drawGore", "drawItems", "drawUi", "drawMap",
    ]
    out = {}
    for k in upd_keys:
        out[f"U:{k}"] = sum(s["updatePhases"][k][0] for s in scenarios) / n
    out["U:other"] = sum(s["updatePhases"]["other"] for s in scenarios) / n
    for k in draw_keys:
        out[f"D:{k}"] = sum(s["drawPhases"][k][0] for s in scenarios) / n
    out["D:other"] = sum(s["drawPhases"]["other"] for s in scenarios) / n
    return out


def render_markdown(history: dict, out_path: str):
    lines = []
    lines.append("# Adamantine — Historical Benchmark Registry & Microscope Report")
    lines.append("")
    lines.append("> Auto-generated by [`scripts/bench-registry.sh`](../scripts/bench-registry.sh) + [`scripts/bench-analyze.py`](../scripts/bench-analyze.py) from [`benchmarks/history.json`](../benchmarks/history.json).")
    lines.append("> Uses standalone `ZBenchHarness` (loaded last, zero Adamantine hooks when testing `Sem Adamantine`, untouched historical C#/Rust builds for every version).")
    lines.append("> **Terraria / tModLoader Update Rule:** Whenever Terraria or tModLoader updates, run `./scripts/bench-registry.sh --baseline-only` (or `--all`) to stamp a fresh epoch baseline automatically.")
    lines.append("")

    epochs = history.get("epochs", {})
    if not epochs:
        lines.append("_No benchmark runs recorded yet._")
        with open(out_path, "w", encoding="utf-8") as f:
            f.write("\n".join(lines) + "\n")
        return

    # Sort epochs newest first
    for epoch_key, epoch in sorted(epochs.items(), key=lambda kv: kv[1].get("updatedAt", ""), reverse=True):
        env = epoch["environment"]
        env_mods = [m for m in env.get("mods", []) if not m.startswith("Adamantine@")]
        targets = epoch["targets"]
        ordered_labels = sorted(targets.keys(), key=target_sort_key)

        lines.append("---")
        lines.append("")
        lines.append(f"## Epoch: `{epoch['epochId']}` (`{epoch['packMode']}`)")
        lines.append("")
        lines.append(f"- **Terraria:** `{env.get('terrariaVersion')}` (release `{env.get('terrariaRelease')}`) | **tModLoader:** `{env.get('tModLoaderVersion')}` (`{env.get('tModLoaderBranch')}`) | **.NET:** `{env.get('dotnet')}`")
        lines.append(f"- **Hardware / OS:** `{env.get('cpu')}` | GPU: `{env.get('gpu')}` | Power: `{env.get('powerProfile')}` | `{env.get('resolution')}`")
        lines.append(f"- **World:** `{env.get('worldSize')}` (seed `{env.get('worldSeed')}`) | **Mods Loaded (excl. Adamantine/Harness):** `{len(env_mods)}` | **Last Updated:** `{epoch.get('updatedAt')}`")
        lines.append("")

        for suite_name, suite_title in [
            ("normal", "Suite `normal` (10 Static / Biome / UI / Combat Scenarios — 150f + 30f warmup)"),
            ("journey", "Suite `journey` (4 × 15s Continuous Traversal & Mobile Combat — 900f + 90f warmup pre-sweep)"),
        ]:
            suite_targets = [lbl for lbl in ordered_labels if suite_name in targets[lbl].get("suites", {})]
            if not suite_targets:
                continue

            lines.append(f"### {suite_title}")
            lines.append("")

            base_label = "no-adamantine" if "no-adamantine" in suite_targets else suite_targets[0]
            base_scenarios = targets[base_label]["suites"][suite_name]["scenarios"]
            base_sum = suite_summary(base_scenarios)
            base_by_id = {s["id"]: s for s in base_scenarios}

            # 1. Executive Evolution Table
            lines.append("#### 1. Evolução por Versão (Média da Suite)")
            lines.append("")
            lines.append("| Versão | Commit | Work (ms) | Speedup vs Puro | Upd / Draw (ms) | FPS Médio | 1% Low FPS | P99 (ms) | Max (ms) | Jitter | Spikes `>16 / >25 / >33ms` | Alloc (KB/f) | GC `0/1/2` | Peak RSS | RT Rebuilds |")
            lines.append("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")

            prev_sum = None
            for lbl in suite_targets:
                t = targets[lbl]
                scs = t["suites"][suite_name]["scenarios"]
                sm = suite_summary(scs)
                disp = DISPLAY_NAMES.get(lbl, f"**`{lbl}`**")
                sp = base_sum["workMs"] / sm["workMs"] if sm["workMs"] > 0.001 else 1.0
                sp_str = "1.00× (base)" if lbl == base_label else f"**{sp:.2f}×**"
                lines.append(
                    f"| {disp} | `{t.get('gitCommit', '-')}` | `{sm['workMs']:.2f}` | {sp_str} | "
                    f"`{sm['updMs']:.2f} / {sm['drawMs']:.2f}` | **{sm['fps']:.1f}** | `{sm['fps1Low']:.1f}` | "
                    f"`{sm['p99Ms']:.1f}` | `{sm['maxMs']:.1f}` | `{sm['jitterMs']:.2f}` | "
                    f"`{sm['spk16']} / {sm['spk25']} / {sm['spk33']}` | `{sm['allocKbF']:.1f}` | "
                    f"`{sm['gc0']}/{sm['gc1']}/{sm['gc2']}` | `{sm['peakRssMb']:.0f} MB` | `{sm['rtRebuilds']}` |"
                )
                prev_sum = sm
            lines.append("")

            # 2. Per-Scenario Matrix across all versions
            lines.append("#### 2. Matriz por Cenário (`Work ms / FPS / 1% Low / Spikes>25 / Alloc KB/f`)")
            lines.append("")
            hdr = "| Cenário | " + " | ".join(DISPLAY_NAMES.get(lbl, lbl) for lbl in suite_targets) + " |"
            sep = "| --- | " + " | ".join("---:" for _ in suite_targets) + " |"
            lines.append(hdr)
            lines.append(sep)

            sc_ids = [s["id"] for s in base_scenarios]
            for sc_id in sc_ids:
                row = [f"`{sc_id}`"]
                for lbl in suite_targets:
                    by_id = {s["id"]: s for s in targets[lbl]["suites"][suite_name]["scenarios"]}
                    s = by_id.get(sc_id)
                    if not s:
                        row.append("-")
                    else:
                        row.append(
                            f"`{s['work']['totalMs']:.2f}ms` / **{s['frametime']['fps']:.1f}** "
                            f"(1% `{s['frametime']['fps1Low']:.0f}`, spk `{s['frametime']['spikes25']}`, `{s['memory']['allocKbF']:.0f}KB`)"
                        )
                lines.append("| " + " | ".join(row) + " |")
            lines.append("")

            # 3. Microscope Sub-Phase X-Ray (Base vs Latest & Previous)
            latest_lbl = suite_targets[-1]
            prev_lbl = suite_targets[-2] if len(suite_targets) >= 2 else None
            latest_scs = targets[latest_lbl]["suites"][suite_name]["scenarios"]
            base_phases = extract_phases(base_scenarios)
            latest_phases = extract_phases(latest_scs)
            prev_phases = extract_phases(targets[prev_lbl]["suites"][suite_name]["scenarios"]) if prev_lbl else None

            lines.append(f"#### 3. Raio-X por Subsistema — `{DISPLAY_NAMES.get(base_label, base_label)}` vs `{latest_lbl}` (Top Gargalos Restantes)")
            lines.append("")
            if prev_lbl and prev_lbl != base_label:
                lines.append(f"| Subsistema | {DISPLAY_NAMES.get(base_label, base_label)} (ms) | `{prev_lbl}` (ms) | **`{latest_lbl}` (ms)** | Δ vs Puro | Δ vs `{prev_lbl}` | % do Work Atual |")
                lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: |")
            else:
                lines.append(f"| Subsistema | {DISPLAY_NAMES.get(base_label, base_label)} (ms) | **`{latest_lbl}` (ms)** | Δ vs Puro | % do Work Atual |")
                lines.append("| --- | ---: | ---: | ---: | ---: |")

            latest_work = max(0.001, suite_summary(latest_scs)["workMs"])
            sorted_phases = sorted(latest_phases.items(), key=lambda kv: kv[1], reverse=True)
            for k, v_lat in sorted_phases:
                v_base = base_phases.get(k, 0.0)
                if v_lat < 0.02 and v_base < 0.05:
                    continue
                d_base = v_lat - v_base
                pct = 100.0 * v_lat / latest_work
                if prev_phases and prev_lbl != base_label:
                    v_prev = prev_phases.get(k, 0.0)
                    d_prev = v_lat - v_prev
                    flag = " ⚠️" if d_prev > 0.15 and v_prev > 0.05 else ""
                    lines.append(f"| `{k}` | `{v_base:.3f}` | `{v_prev:.3f}` | **`{v_lat:.3f}`**{flag} | `{d_base:+.3f}` | `{d_prev:+.3f}` | `{pct:.1f}%` |")
                else:
                    lines.append(f"| `{k}` | `{v_base:.3f}` | **`{v_lat:.3f}`** | `{d_base:+.3f}` | `{pct:.1f}%` |")
            lines.append("")

            # 4. Automated Regression & Bottleneck Alerts
            alerts = []
            if prev_lbl and prev_lbl != base_label:
                prev_by_id = {s["id"]: s for s in targets[prev_lbl]["suites"][suite_name]["scenarios"]}
                for s in latest_scs:
                    ps = prev_by_id.get(s["id"])
                    if ps:
                        dw = s["work"]["totalMs"] - ps["work"]["totalMs"]
                        if dw > 0.25 and dw / max(0.1, ps["work"]["totalMs"]) > 0.05:
                            alerts.append(f"- ⚠️ **Regressão vs `{prev_lbl}` em `{s['id']}`:** work `{ps['work']['totalMs']:.2f} → {s['work']['totalMs']:.2f} ms` (`+{dw:.2f} ms`)")
                        ds = s["frametime"]["spikes25"] - ps["frametime"]["spikes25"]
                        if ds >= 3:
                            alerts.append(f"- ⚠️ **Aumento de Spikes (`>25ms`) vs `{prev_lbl}` em `{s['id']}`:** `{ps['frametime']['spikes25']} → {s['frametime']['spikes25']}`")

            # Top bottlenecks in latest
            top_bottlenecks = [(k, v) for k, v in sorted_phases if k not in ("D:other", "U:other") and v >= 0.15][:6]
            if top_bottlenecks:
                bn_str = ", ".join(f"`{k}` (`{v:.2f} ms`)" for k, v in top_bottlenecks)
                alerts.append(f"- 🔎 **Maiores gargalos mensuráveis em `{latest_lbl}`:** {bn_str}")

            # 5. Spike Forensics (worst spikes in latest)
            lines.append(f"#### 4. Diagnóstico Automático & Forense dos Piores Spikes (`{latest_lbl}`)")
            lines.append("")
            for a in alerts:
                lines.append(a)
            lines.append("")
            lines.append("| Cenário | Pior Frame (`f` / `t`) | `dtMs` | `Upd / Draw` | Alloc / GC | Posição `(TileX, TileY)` | RT Rebuilds | Subfase Culpada |")
            lines.append("| --- | ---: | ---: | ---: | ---: | ---: | --- | --- |")
            for s in latest_scs:
                spks = s.get("topSpikes", [])
                if not spks:
                    continue
                top_show = spks[:2] if suite_name == "journey" else spks[:1]
                for r in top_show:
                    lines.append(
                        f"| `{s['id']}` | `f{r['f']}` (`t={r['sec']}s`) | **{r['dt']:.1f} ms** | "
                        f"`{r['upd']:.1f} / {r['draw']:.1f}` | `{r['allocKb']:.0f}KB` (`gc +{r['gc0']}/+{r['gc1']}`) | "
                        f"`({r['x']}, {r['y']})` | `{rt_flags_str(r['rt'])}` | `{r['top']}` (`{r['topMs']:.2f} ms`) |"
                    )
            lines.append("")

            # Per-second timeline for Journey in latest
            if suite_name == "journey":
                lines.append(f"<details><summary>Timeline Segundo-a-Segundo (`{latest_lbl}` — 15s por cenário)</summary>")
                lines.append("")
                for s in latest_scs:
                    lines.append(f"**`{s['id']}`** (Total RT Rebuilds: `{s['drawPhases']['rtRebuilds']}`, Histogram `<8 / 8-12 / 12-16.7 / 16.7-20 / 20-25 / 25-33 / >=33ms`: `{s['frametime']['histogram']}`):")
                    lines.append("")
                    lines.append("| Seg | Avg dt | Max dt | Upd / Draw | Spk `>16/>25` | Alloc KB/f | GC `0/1` | Tile `(X,Y)` | RT | Top Phase |")
                    lines.append("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |")
                    for b in s.get("timeline", []):
                        lines.append(
                            f"| `{b['s']}s` | `{b['dt']:.1f}` | `{b['max']:.1f}` | `{b['upd']:.1f}/{b['draw']:.1f}` | "
                            f"`{b['spk16']}/{b['spk25']}` | `{b['alloc']:.0f}` | `{b['gc0']}/{b['gc1']}` | "
                            f"`({b['x']},{b['y']})` | `{b['rt']}` | `{b['top']}` (`{b['topMs']:.1f}ms`) |"
                        )
                    lines.append("")
                lines.append("</details>")
                lines.append("")

        # Modpack manifest collapsible
        if env_mods:
            lines.append(f"<details><summary>Manifesto do Modpack ({len(env_mods)} mods registrados nesta época)</summary>")
            lines.append("")
            lines.append(", ".join(f"`{m}`" for m in env_mods))
            lines.append("")
            lines.append("</details>")
            lines.append("")

    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--ingest", help="Path to ZBenchHarness bench-report.json to ingest")
    p.add_argument("--history", required=True, help="Path to benchmarks/history.json")
    p.add_argument("--markdown", required=True, help="Path to docs/BENCHMARK_HISTORY.md")
    p.add_argument("--cpu", default="unknown")
    p.add_argument("--power-profile", default="unknown")
    p.add_argument("--pack-mode", default="modpack")
    p.add_argument("--run-dir", default="")
    args = p.parse_args()

    history = load_history(args.history)
    if args.ingest:
        ingest_report(history, args.ingest, args.cpu, args.power_profile, args.pack_mode, args.run_dir)
        save_history(args.history, history)

    render_markdown(history, args.markdown)
    print(f"[bench-analyze] Updated {args.history} and {args.markdown}")


if __name__ == "__main__":
    main()
