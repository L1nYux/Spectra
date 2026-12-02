"""Run the real Windows Harness against fixture or live model transports."""
import argparse
from collections import defaultdict
import json
import math
from pathlib import Path
import subprocess


def percentile(values, fraction):
    return sorted(values)[max(0, math.ceil(len(values) * fraction) - 1)] if values else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("mock", "live", "local"), default="mock")
    parser.add_argument("--runner", type=Path, required=True, help="Verify.exe built by tests/verify.ps1")
    parser.add_argument("--endpoint", default="")
    parser.add_argument("--model", default="")
    parser.add_argument("--model-path", default="")
    parser.add_argument("--output", type=Path, default=Path(".build/eval"))
    args = parser.parse_args()
    if args.mode == "live" and not (args.endpoint and args.model):
        parser.error("live requires --endpoint and --model (key from L1NYUX_EVAL_API_KEY)")
    if args.mode == "local" and not args.model_path:
        parser.error("local requires --model-path")
    results = []
    for case_file in sorted(Path(__file__).with_name("cases").glob("*.json")):
        source = json.loads(case_file.read_text(encoding="utf-8"))
        try:
            run = subprocess.run([str(args.runner.resolve()), "eval", str(case_file.resolve()), args.mode,
                                  args.endpoint, args.model, args.model_path], capture_output=True, timeout=200)
            if run.returncode != 0:
                raise ValueError("Runner returned exit code " + str(run.returncode))
            result = json.loads(run.stdout.decode("utf-8").splitlines()[-1])
        except (ValueError, IndexError, subprocess.TimeoutExpired) as error:
            result = {"id": source["id"], "title": source["title"], "category": source["category"],
                      "passed": False, "steps": 0, "tokens": 0, "latency_ms": 0, "failures": [str(error)]}
        results.append(result)
        print(("PASS" if result["passed"] else "FAIL") + " " + result["id"])
    categories = defaultdict(list)
    for result in results:
        categories[result["category"]].append(result)
    passed = sum(r["passed"] for r in results)
    times = [r["latency_ms"] for r in results]
    report = {"mode": args.mode, "passed": passed, "total": len(results),
              "pass_rate": passed / max(1, len(results)),
              "categories": {k: {"passed": sum(r["passed"] for r in v), "total": len(v)} for k, v in categories.items()},
              "average_steps": sum(r["steps"] for r in results) / max(1, len(results)),
              "total_tokens": sum(r["tokens"] for r in results),
              "p50_ms": percentile(times, .5), "p95_ms": percentile(times, .95), "cases": results}
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    summary = [f"# Eval · {args.mode}", "", f"Passed {passed}/{len(results)} ({report['pass_rate']:.0%}).",
               f"Average steps {report['average_steps']:.1f} · tokens {report['total_tokens']} · "
               f"P50 {report['p50_ms']} ms · P95 {report['p95_ms']} ms.", "",
               "| Category | Passed |", "| --- | ---: |"]
    summary.extend(f"| {k} | {v['passed']}/{v['total']} |" for k, v in report["categories"].items())
    summary.extend(["", "| Case | Result |", "| --- | --- |"])
    for result in results:
        details = "PASS" if result["passed"] else "FAIL · " + " / ".join(result["failures"])
        summary.append(f"| {result['id']} · {result['title']} | {details.replace('|', '/').replace(chr(10), ' ')} |")
    (args.output / "report.md").write_text("\n".join(summary) + "\n", encoding="utf-8")
    return 0 if passed == len(results) and results else 1


if __name__ == "__main__":
    raise SystemExit(main())
