"""Adds up Cobertura reports by folder of src, and fails when a folder the plan names is below the threshold.

    summary.py <percentage> <report>...

A line counts as run when one of the reports ran it. Generated code is left out: its generator has its own tests.
"""
import collections
import sys
import xml.etree.ElementTree as ElementTree

GATED = (
    "Evariops.Kubernetes/Operators",
    "Evariops.Kubernetes.Client/Informers",
    "Evariops.Kubernetes/Coordination",
)


def main() -> int:
    threshold = float(sys.argv[1])
    files: dict[str, dict[int, bool]] = collections.defaultdict(dict)
    for report in sys.argv[2:]:
        for entry in ElementTree.parse(report).getroot().iter("class"):
            path = entry.get("filename", "").replace("\\", "/")
            if "/src/" not in path or "/obj/" in path or "/Generated/" in path:
                continue
            lines = files[path.rsplit("/src/", 1)[1]]
            for line in entry.iter("line"):
                number = int(line.get("number", "0"))
                lines[number] = lines.get(number, False) or int(line.get("hits", "0")) > 0

    folders: dict[str, list[int]] = collections.defaultdict(lambda: [0, 0])
    for path, lines in files.items():
        total = folders[path.rsplit("/", 1)[0]]
        total[0] += sum(lines.values())
        total[1] += len(lines)

    failed = []
    print("| Folder | Lines run | |\n|---|---|---|")
    for folder in sorted(folders):
        run, count = folders[folder]
        share = 100 * run / count
        low = folder in GATED and share < threshold
        if low:
            failed.append(f"{folder} is covered at {share:.1f} %, below {threshold:g} %")
        print(f"| {folder} | {run} / {count} | {share:.1f} %{' (below the threshold)' if low else ''} |")

    # A folder renamed, or a report that holds nothing, must not pass for covered.
    failed.extend(f"{folder} is in no report" for folder in GATED if folder not in folders)
    for reason in failed:
        print(f"::error::{reason}", file=sys.stderr)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
