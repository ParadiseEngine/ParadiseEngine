"""Alternating A/B timing of the SDF benchmark across configurations, on any OS.

abx.py ROUNDS CONFIG [CONFIG ...] -- [benchmark args...]

CONFIG is LABEL=DIR or LABEL=DIR@ENV=VALUE[,ENV=VALUE]: a clone whose benchmark is built
(dotnet build -c Release -f net11.0 -p:ParadiseProfiling=true
src/Rendering/Paradise.Rendering.Sdf.Benchmarks) and the environment to run it with.

Each round runs every configuration once, in an order that rotates from round to round, so
drift (thermals, background load) spreads over all of them. The report is the median over
rounds of each scene's Frame ms (and GPU ms when timestamps are on), with the spread, and each
configuration's ratio to the first.

Example:
  python abx.py 6 main=../pe-main exp=../pe-exp half=../pe-exp@PARADISE_SDF_EXPERIMENT=refl-half -- --only garden-reflections,garden-all
"""
import os
import re
import statistics
import subprocess
import sys

DLL = os.path.join("src", "Rendering", "Paradise.Rendering.Sdf.Benchmarks", "bin", "Release", "net11.0",
                   "Paradise.Rendering.Sdf.Benchmarks.dll")
ROW = re.compile(r"\| (\S+) \| (\d+) \| ([\d.]+) \| ([\d.]+) \| ([\d.]+) \|")


def parse_config(text):
    label, rest = text.split("=", 1)
    env = {}
    if "@" in rest:
        rest, assignments = rest.split("@", 1)
        for pair in assignments.split(","):
            key, value = pair.split("=", 1)
            env[key] = value
    return label, rest, env


def main():
    args = sys.argv[1:]
    if "--" in args:
        split = args.index("--")
        bench = args[split + 1:]
        args = args[:split]
    else:
        bench = []
    rounds = int(args[0])
    configs = [parse_config(a) for a in args[1:]]
    frame = {label: {} for label, _, _ in configs}
    gpu = {label: {} for label, _, _ in configs}
    order = []
    for r in range(rounds):
        shift = r % len(configs)
        for label, directory, env in configs[shift:] + configs[:shift]:
            run_env = dict(os.environ)
            run_env.update(env)
            out = subprocess.run(["dotnet", DLL, *bench], cwd=directory, env=run_env, capture_output=True, text=True)
            if out.returncode != 0:
                print(label, "failed", out.stdout[-3000:], out.stderr[-3000:], file=sys.stderr)
                sys.exit(1)
            for line in out.stdout.splitlines():
                m = ROW.match(line)
                if not m:
                    continue
                name = m.group(1)
                if name not in order:
                    order.append(name)
                gpu[label].setdefault(name, []).append(float(m.group(3)))
                frame[label].setdefault(name, []).append(float(m.group(5)))
            print(f"round {r + 1}/{rounds}: {label} done", file=sys.stderr)

    first = configs[0][0]
    labels = [label for label, _, _ in configs]
    for title, table in (("Frame ms (wall clock)", frame), ("GPU ms (timestamps)", gpu)):
        if all(statistics.median(table[first][n]) == 0 for n in order):
            continue
        print(f"\n### {title}, median of {rounds} rounds\n")
        print("| Scene | " + " | ".join(labels) + " | " + " | ".join(f"{l}/{first}" for l in labels[1:]) + " |")
        print("|---|" + "---:|" * (2 * len(labels) - 1))
        for name in order:
            medians = [statistics.median(table[l][name]) for l in labels]
            cells = [f"{m:.2f} ({min(table[l][name]):.2f}..{max(table[l][name]):.2f})" for m, l in zip(medians, labels)]
            ratios = [f"{m / medians[0]:.3f}" if medians[0] else "-" for m in medians[1:]]
            print(f"| {name} | " + " | ".join(cells) + " | " + " | ".join(ratios) + " |")


if __name__ == "__main__":
    main()
