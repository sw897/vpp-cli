import argparse
import csv
import json
import subprocess
from pathlib import Path

from make_fixtures import create, write


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


class Smoke:
    def __init__(self, executable, destination):
        self.executable = executable.resolve(strict=True)
        self.destination = destination.resolve()
        create(self.destination)
        self.steps = []

    def call(self, name, command, input_path=None, output=True, exit_code=0, **options):
        args = [str(self.executable), command]
        if input_path is not None:
            args.append(str(input_path))
        if output:
            args.extend(("--out", str(self.destination / name)))
        for key, value in options.items():
            args.append("--" + key.replace("_", "-"))
            if value is not True:
                args.append(str(value))
        proc = subprocess.run(args, cwd=self.destination, capture_output=True, encoding="utf-8",
                              timeout=205, check=False)
        (self.destination / (name + ".stderr.txt")).write_text(proc.stderr, encoding="utf-8")
        (self.destination / (name + ".stdout.json")).write_text(proc.stdout, encoding="utf-8")
        if proc.returncode != exit_code:
            raise RuntimeError(f"{name} exited {proc.returncode}, expected {exit_code}: {proc.stdout}\n{proc.stderr}")
        response = json.loads(proc.stdout)
        self.steps.append({
            "step": name, "command": args, "exitCode": proc.returncode,
            "elapsedMs": response.get("elapsedMs"), "code": response.get("code"),
        })
        write(self.destination, "steps.json", self.steps)
        return response

    def execute(self):
        root = self.destination
        ver = subprocess.run([str(self.executable), "--version"], cwd=root, capture_output=True, encoding="utf-8", timeout=30, check=True)
        ver_json = self.call("version-json", "--version", output=False, json=True)
        assert ver.stdout.strip() == f"vpp {ver_json['cliVersion']}" and ver_json["schemaVersion"] == 1
        catalog = self.call("catalog", "capabilities", output=False, json=True)
        assert catalog["templateCount"] > 0 and catalog["sdk"]["installed"]
        geom = self.call("geometry-build", "project-build", root / "geometry.json", timeout=120)
        assert {t["form"] for t in geom["templates"]} == {"type-template", "instance-template"}
        self.call("geometry-static", "inspect", geom["project"])
        static = read(root / "geometry-static/inspection.json")
        assert static["parsed"] and any(t["name"] == "Measure" for t in static["tools"])
        self.call("geometry-inspect", "inspect", geom["project"], sdk=True, timeout=120)
        inspection = read(root / "geometry-inspect/sdk-inspection.json")
        assert inspection["tools"][0]["scriptReady"]
        assert any(t["savedValues"].get("RunParams.NumPoints") == 2 for t in inspection["tools"])
        run = self.call("geometry-run", "run-images", geom["project"], images=root / "images.json",
                        csv_outputs="Distance", timeout=180, frame_timeout=60)
        assert run["frames"] == 4 and run["executionErrorFrames"] == 0
        verified = self.call("geometry-verify", "verify", root / "geometry-run", expect=root / "checks.json")
        assert verified["passed"] == 12 and not verified["failed"]
        with (root / "geometry-run/outputs.csv").open(encoding="utf-8", newline="") as file:
            assert [row["Distance"] for row in csv.DictReader(file)] == ["5", "13", "", "5"]
        skipped = read(root / "geometry-run/frame-002/frame.json")
        meter = next(t for t in skipped["tools"] if t["path"].endswith("/Measure"))
        assert meter["executions"] == 0 and meter["snapshot"]["values"]["Distance"] == 13
        self.check_scaffold(geom, run, catalog["sdk"]["root"])

        linked = self.call("linked-build", "project-build", root / "native-links.json", timeout=120)
        self.call("linked-run", "run-images", linked["project"], images=root / "training-images.json",
                  timeout=150, frame_timeout=60)
        linked_frame = read(root / "linked-run/frame-000/frame.json")
        assert linked_frame["rootStatus"]["result"] == "Accept" and linked_frame["outputs"]["Distance"] == 10
        self.call("linked-inspect", "inspect", linked["project"], sdk=True, timeout=120)
        self.call("linked-evidence", "diagnose", root / "linked-inspect", run=root / "linked-run")
        graph = (root / "linked-evidence/structure.mmd").read_text(encoding="utf-8")
        assert "Outputs Distance" in graph and graph.count("-->|") == 3

        trained = self.call("training-build", "project-build", root / "training.json", timeout=120)
        self.call("training-readback", "inspect", trained["project"], sdk=True, timeout=120)
        restored = read(root / "training-readback/sdk-inspection.json")
        assert any(t["savedValues"].get("Pattern.Trained") for t in restored["tools"])
        self.call("training-run", "run-images", trained["project"], images=root / "training-images.json",
                  timeout=150, frame_timeout=60)
        events = read(root / "training-run/frame-000/trace.json")
        assert any(e["path"].endswith("/pat") and e["snapshot"]["values"]["Results"]["count"] > 0 for e in events)

        (root / "notes.md").write_text(
            "<!-- vpp-sha256: " + geom["projectSha256"] + " -->\n# Geometry\n"
            "Frame 2 skips the measurement. [EV-F0002]\n", encoding="utf-8")
        self.call("evidence", "diagnose", root / "geometry-inspect", run=root / "geometry-run", notes=root / "notes.md")
        assert (root / "evidence/handoff.md").is_file()
        mismatch = self.call("wrong-project", "diagnose", root / "geometry-inspect", run=root / "linked-run", exit_code=2)
        assert mismatch["code"] == "EVIDENCE_PROJECT_MISMATCH"
        (root / "bad-notes.md").write_text(
            "<!-- vpp-sha256: " + geom["projectSha256"] + " -->\n[EV-F9999]\n", encoding="utf-8")
        citation = self.call("wrong-reference", "diagnose", root / "geometry-inspect", run=root / "geometry-run",
                             notes=root / "bad-notes.md", exit_code=2)
        assert citation["code"] == "NOTES_REFERENCE"
        wrong = {"schemaVersion": 1, "checks": [{"id": "bad-value", "frame": 0, "path": "/outputs/Distance", "equals": 0}]}
        write(root, "wrong-check.json", wrong)
        result = self.call("wrong-verification", "verify", root / "geometry-run", expect=root / "wrong-check.json", exit_code=4)
        assert result["failed"] == 1
        print(f"{len(self.steps)} command results checked in {root}")

    def check_scaffold(self, geometry, run, sdk_root):
        root = self.destination
        host = "Job[0]:MeasureJob/Geometry"
        report = host + "/FrameMeasurement"
        outputs = [
            {"key": "distance", "host": host, "terminal": "Distance", "type": "System.Double", "allowMissing": True},
            {"key": "guarded", "host": host, "terminal": "LatchedDistance", "type": "System.Double",
             "allowMissing": True, "validWhen": "MeasurementValid"},
            {"key": "nested", "host": report, "terminal": "Distance", "type": "System.Double", "allowMissing": True},
        ]
        contract = {
            "schemaVersion": 1,
            "inputSha256": geometry["projectSha256"],
            "inputs": [{"key": "correction", "host": host, "terminal": "CorrectionPx", "type": "System.Double"}],
            "outputs": outputs,
        }
        write(root, "contract.json", contract)
        wrong = {**contract, "outputs": [{**outputs[0], "type": "System.String"}]}
        write(root, "wrong-contract.json", wrong)
        mismatch = self.call("scaffold-wrong-type", "scaffold-csharp", root / "geometry-inspect",
                             contract=root / "wrong-contract.json", exit_code=2)
        assert mismatch["code"] == "SCAFFOLD_PORT_TYPE"
        assert not (root / "scaffold-wrong-type/VppCaller.cs").exists()
        generated = self.call("scaffold", "scaffold-csharp", root / "geometry-inspect", contract=root / "contract.json")
        assert generated["inputCount"] == 1 and generated["outputCount"] == 3
        source = root / "scaffold"
        assert (source / "contract.json").read_bytes() == (root / "contract.json").read_bytes()
        subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", generated["build"], "-SdkRoot", sdk_root], cwd=source, check=True, timeout=60)
        write(root, "scaffold-inputs.json", {"correction": 2.5})
        proc = subprocess.run([str(source / "bin/VppSample.exe"), geometry["project"], str(root / "images.json"),
                               str(root / "scaffold-inputs.json"), "60"], cwd=source, check=True, timeout=150,
                              capture_output=True, encoding="utf-8")
        (root / "scaffold-run.jsonl").write_text(proc.stdout, encoding="utf-8")
        actual = [json.loads(line) for line in proc.stdout.splitlines()]
        expected = read(Path(run["run"]))["frames"]
        assert len(actual) == len(expected) == 4
        for sample, baseline in zip(actual, expected):
            assert sample["inputSha256"] == geometry["projectSha256"] and not sample["executionError"]
            for value in ("sequence", "imageSha256", "acquiredSha256", "iterations", "stopped"):
                assert sample[value] == baseline[value], value
            distance = baseline["outputs"]["Distance"]
            assert sample["outputs"] == {"distance": distance, "nested": distance,
                                         "guarded": None if distance is None else distance + 2.5}
        missing = expected[2]
        cached = next(tool for tool in missing["tools"] if tool["path"] == report)
        assert missing["outputs"]["LatchedDistance"] == 13 and not missing["outputs"]["MeasurementValid"]
        assert cached["executions"] == 0 and cached["snapshot"]["outputs"]["Distance"] == 13
        assert actual[2]["sources"]["guarded"]["state"] == "invalid"
        assert actual[2]["sources"]["nested"]["state"] == "not-run"


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("executable", type=Path)
    parser.add_argument("destination", type=Path)
    arguments = parser.parse_args()
    Smoke(arguments.executable, arguments.destination).execute()
