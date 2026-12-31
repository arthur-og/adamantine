#!/usr/bin/env python3
"""
Head-to-Head Competitor Benchmark Analyzer & Markdown Report Generator.
Persists structured runs in benchmarks/competitors.json and renders docs/COMPETITOR_BENCHMARKS.md.
"""

import argparse
import json
import os

TARGET_ORDER = [
    "no-perf-mod",
    "NotQuiteNitrate",
    "tOptimization",
    "ClientsideLagPrevention",
    "LagRemover",
    "Adamantine",
]

TARGET_META = {
    "no-perf-mod": {
        "display": "Sem Mod de Performance (Puro)",
        "workshop": "-",
        "category": "Baseline",
        "config": "Nenhum mod de performance carregado (somente ZBenchHarness)",
    },
    "NotQuiteNitrate": {
        "display": "Not Quite Nitrate",
        "workshop": "3436253565",
        "category": "Engine (0% perda visual)",
        "config": "Padrão (`BetterLiquidSlopes=false`; todas otimizações core ativas)",
    },
    "tOptimization": {
        "display": "tOptimization",
        "workshop": "3785078221",
        "category": "Engine (0% perda visual)",
        "config": "Preset oficial `Recommended` (Core + Fargo's Souls ativos)",
    },
    "ClientsideLagPrevention": {
        "display": "Clientside Lag Prevention",
        "workshop": "2954039007",
        "category": "Visual-Reducing (Destrutivo)",
        "config": "`SkipBlack=Always`, `IgnoreDust/Gore/Rain=IfBossAlive`, `IgnoreCombatText=Never`",
    },
    "LagRemover": {
        "display": "Lag Remover",
        "workshop": "2840594640",
        "category": "Visual-Reducing (Destrutivo)",
        "config": "Padrão máximo (`Gore/Dust/CombatText=Hide all`, `KillProjectiles=true`, `RemoveSentries=true`)",
    },
    "Adamantine": {
        "display": "**Adamantine v0.2.0**",
        "workshop": "3859750416",
        "category": "Engine + Rust SIMD (0% perda visual)",
        "config": "Padrão (`MasterEnabled=true`, `BossAutoBoost=true`, `Governor=true`, 0% perda visual)",
    },
}

PERF_MOD_PREFIXES = ("Adamantine@", "NotQuiteNitrate@", "tOptimization@", "ClientsideLagPrevention@", "LagRemover@", "HighFPSSupport@")


def sort_key(lbl: str):
    return (0, TARGET_ORDER.index(lbl), lbl) if lbl in TARGET_ORDER else (1, 999, lbl)


def load_json(path: str) -> dict:
    if os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    return {"schemaVersion": 1, "epochs": {}}


def save_json(path: str, data: dict):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2)


def detect_mod_version(mods_list: list, label: str) -> str:
    if label == "no-perf-mod":
        return "NONE"
    prefix = label + "@"
    for m in mods_list:
        if m.startswith(prefix):
            return m.split("@", 1)[1]
    return "unknown"


def ingest(history: dict, report_path: str, cpu: str, power_profile: str, pack_mode: str, run_dir: str):
    with open(report_path, "r", encoding="utf-8") as f:
        rep = json.load(f)

    epoch_id = rep["epochId"]
    epoch_key = f"{epoch_id}__{pack_mode}"
    raw_mods = rep["environment"].get("mods", [])
    label = rep["target"]["label"]
    mod_ver = detect_mod_version(raw_mods, label)

    env = dict(rep["environment"])
    env["cpu"] = cpu
    env["powerProfile"] = power_profile
    env["packMode"] = pack_mode
    env["mods"] = [m for m in raw_mods if not m.startswith(PERF_MOD_PREFIXES)]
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

    entry = epoch["targets"].setdefault(label, {"label": label, "suites": {}})
    entry["modVersion"] = mod_ver
    entry["timestamp"] = rep["timestamp"]
    entry["runDir"] = os.path.basename(run_dir) if run_dir else ""

    by_suite = {}
    for sc in rep["scenarios"]:
        by_suite.setdefault(sc["suite"], []).append(sc)
    for sname, scs in by_suite.items():
        entry["suites"][sname] = {"timestamp": rep["timestamp"], "scenarios": scs}


def summarize(scs: list) -> dict:
    n = len(scs)
    if not n:
        return {}
    return {
        "workMs": sum(s["work"]["totalMs"] for s in scs) / n,
        "updMs": sum(s["work"]["updAvgMs"] for s in scs) / n,
        "drawMs": sum(s["work"]["drawAvgMs"] for s in scs) / n,
        "fps": sum(s["frametime"]["fps"] for s in scs) / n,
        "fps1Low": sum(s["frametime"]["fps1Low"] for s in scs) / n,
        "p99Ms": sum(s["frametime"]["p99Ms"] for s in scs) / n,
        "maxMs": max(s["frametime"]["maxMs"] for s in scs),
        "jitterMs": sum(s["frametime"]["jitterMs"] for s in scs) / n,
        "spk16": sum(s["frametime"]["spikes16"] for s in scs),
        "spk25": sum(s["frametime"]["spikes25"] for s in scs),
        "spk33": sum(s["frametime"]["spikes33"] for s in scs),
        "allocKbF": sum(s["memory"]["allocKbF"] for s in scs) / n,
        "gc0": sum(s["memory"]["gc0"] for s in scs),
        "gc1": sum(s["memory"]["gc1"] for s in scs),
        "gc2": sum(s["memory"]["gc2"] for s in scs),
        "peakRssMb": max(s["memory"]["peakRssMb"] for s in scs),
        "blur": sum(s["drawPhases"]["lightBlur"][0] for s in scs) / n,
        "scan": sum(s["drawPhases"]["lightScan"][0] for s in scs) / n,
        "metrics": sum(s["drawPhases"]["sceneMetrics"][0] for s in scs) / n,
        "rTiles": sum(s["drawPhases"]["renderTiles"][0] for s in scs) / n,
        "rBg": sum(s["drawPhases"]["renderBg"][0] for s in scs) / n,
        "rWater": sum(s["drawPhases"]["renderWater"][0] for s in scs) / n,
        "drawUi": sum(s["drawPhases"]["drawUi"][0] for s in scs) / n,
        "dOther": sum(s["drawPhases"]["other"] for s in scs) / n,
        "uProjs": sum(s["updatePhases"]["projs"][0] for s in scs) / n,
        "uPlayers": sum(s["updatePhases"]["players"][0] for s in scs) / n,
        "uWorldGen": sum(s["updatePhases"]["worldGen"][0] for s in scs) / n,
    }


def render_md(history: dict, out_path: str):
    lines = [
        "# Adamantine — Head-to-Head Competitor Benchmarks (Steam Workshop)",
        "",
        "> Auto-generated by [`scripts/bench-competitors.sh`](../scripts/bench-competitors.sh) + [`scripts/bench-competitors-analyze.py`](../scripts/bench-competitors-analyze.py) from [`benchmarks/competitors.json`](../benchmarks/competitors.json).",
        "> Every mod runs in isolation inside the exact same deterministic world (`ZBenchHarness`, zero optimization hooks in the harness), with its official recommended / fair active configuration.",
        "> **Fairness Distinction:** Engine optimizers (**Adamantine**, **tOptimization**, **Not Quite Nitrate**) preserve 100% of visuals and gameplay. Visual-reducing mods (**Clientside Lag Prevention**, **Lag Remover**) delete dust/gore/rain/combat text or kill distant projectiles to trade visual fidelity for FPS — both categories are clearly labeled below.",
        "",
        "## Metodologia & Configuração Justa de Cada Mod",
        "",
        "| Mod | Workshop ID | Categoria | Configuração Usada no Benchmark |",
        "| --- | ---: | --- | --- |",
    ]
    for k in TARGET_ORDER:
        m = TARGET_META[k]
        lines.append(f"| {m['display']} | `{m['workshop']}` | {m['category']} | {m['config']} |")
    lines.append("")

    epochs = history.get("epochs", {})
    for ek, ep in sorted(epochs.items(), key=lambda kv: (kv[1]["packMode"] != "modpack", kv[1].get("updatedAt", "")), reverse=False):
        env = ep["environment"]
        tgts = ep["targets"]
        ordered = sorted(tgts.keys(), key=sort_key)

        lines.append("---")
        lines.append("")
        lines.append(f"## Ambiente: `{ep['packMode'].upper()}` — `{ep['epochId']}`")
        lines.append("")
        lines.append(f"- **Terraria:** `{env.get('terrariaVersion')}` | **tModLoader:** `{env.get('tModLoaderVersion')}` | **.NET:** `{env.get('dotnet')}`")
        lines.append(f"- **Hardware / Config:** `{env.get('cpu')}` | Power: `{env.get('powerProfile')}` | `{env.get('resolution')}` | World: `{env.get('worldSize')}` (`{env.get('worldSeed')}`) | Content Mods: `{env.get('modCount')}`")
        lines.append("")

        for sname, stitle in [
            ("normal", "Suite `normal` (10 Cenários Estáticos / Biomas / UI / Combate)"),
            ("journey", "Suite `journey` (4 × 15s Travessia Contínua & Combate Móvel = 3.600 frames)"),
        ]:
            avail = [lbl for lbl in ordered if sname in tgts[lbl].get("suites", {})]
            if not avail:
                continue

            base_lbl = "no-perf-mod" if "no-perf-mod" in avail else avail[0]
            base_scs = tgts[base_lbl]["suites"][sname]["scenarios"]
            base_sm = summarize(base_scs)

            lines.append(f"### {stitle}")
            lines.append("")
            lines.append("| Mod | Versão | Categoria | Work (ms) | Speedup vs Puro | Upd / Draw | FPS Médio | 1% Low | P99 (ms) | Spikes `>16 / >25 / >33ms` | Alloc (KB/f) | GC `0/1/2` | Peak RSS |")
            lines.append("| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")

            for lbl in avail:
                meta = TARGET_META.get(lbl, {"display": lbl, "category": "Other"})
                sm = summarize(tgts[lbl]["suites"][sname]["scenarios"])
                sp = base_sm["workMs"] / sm["workMs"] if sm["workMs"] > 0.001 else 1.0
                sp_str = "1.00× (base)" if lbl == base_lbl else f"**{sp:.2f}×**"
                ver = tgts[lbl].get("modVersion", "-")
                lines.append(
                    f"| {meta['display']} | `{ver}` | {meta['category']} | `{sm['workMs']:.2f}` | {sp_str} | "
                    f"`{sm['updMs']:.2f} / {sm['drawMs']:.2f}` | **{sm['fps']:.1f}** | `{sm['fps1Low']:.1f}` | `{sm['p99Ms']:.1f}` | "
                    f"`{sm['spk16']} / {sm['spk25']} / {sm['spk33']}` | `{sm['allocKbF']:.1f}` | "
                    f"`{sm['gc0']}/{sm['gc1']}/{sm['gc2']}` | `{sm['peakRssMb']:.0f} MB` |"
                )
            lines.append("")

            # Sub-phase X-Ray table across all rivals
            lines.append("#### Raio-X por Subsistema (ms médio/frame)")
            lines.append("")
            lines.append("| Mod | `LightBlur` | `LightScan` | `Metrics` | `RenderTiles` | `RenderBg` | `RenderWater` | `DrawUI` | `D:other` | `U:projs` | `U:players` | `U:worldGen` |")
            lines.append("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
            for lbl in avail:
                meta = TARGET_META.get(lbl, {"display": lbl})
                sm = summarize(tgts[lbl]["suites"][sname]["scenarios"])
                lines.append(
                    f"| {meta['display']} | `{sm['blur']:.3f}` | `{sm['scan']:.3f}` | `{sm['metrics']:.3f}` | "
                    f"`{sm['rTiles']:.3f}` | `{sm['rBg']:.3f}` | `{sm['rWater']:.3f}` | `{sm['drawUi']:.3f}` | "
                    f"`{sm['dOther']:.3f}` | `{sm['uProjs']:.3f}` | `{sm['uPlayers']:.3f}` | `{sm['uWorldGen']:.3f}` |"
                )
            lines.append("")

            # Per-scenario Work ms + FPS table
            lines.append("#### Matriz por Cenário (`Work ms` / `FPS` / `Alloc KB/f`)")
            lines.append("")
            hdr = "| Cenário | " + " | ".join(TARGET_META.get(l, {"display": l})["display"].replace("**", "") for l in avail) + " |"
            sep = "| --- | " + " | ".join("---:" for _ in avail) + " |"
            lines.append(hdr)
            lines.append(sep)
            for sc_id in [s["id"] for s in base_scs]:
                row = [f"`{sc_id}`"]
                for lbl in avail:
                    by_id = {s["id"]: s for s in tgts[lbl]["suites"][sname]["scenarios"]}
                    s = by_id.get(sc_id)
                    if not s:
                        row.append("-")
                    else:
                        row.append(f"`{s['work']['totalMs']:.2f}ms` / **{s['frametime']['fps']:.1f}** (`{s['memory']['allocKbF']:.0f}KB`)")
                lines.append("| " + " | ".join(row) + " |")
            lines.append("")

    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--ingest", help="Path to bench-report.json")
    p.add_argument("--history", required=True)
    p.add_argument("--markdown", required=True)
    p.add_argument("--cpu", default="unknown")
    p.add_argument("--power-profile", default="unknown")
    p.add_argument("--pack-mode", default="modpack")
    p.add_argument("--run-dir", default="")
    args = p.parse_args()

    h = load_json(args.history)
    if args.ingest:
        ingest(h, args.ingest, args.cpu, args.power_profile, args.pack_mode, args.run_dir)
        save_json(args.history, h)
    render_md(h, args.markdown)
    print(f"[bench-competitors-analyze] Updated {args.history} and {args.markdown}")


if __name__ == "__main__":
    main()
