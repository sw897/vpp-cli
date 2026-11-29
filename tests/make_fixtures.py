import hashlib
import json
import struct
import sys
from pathlib import Path


def gray_bmp(path, w, h, color):
    stride = (w + 3) // 4 * 4
    pixels = b"".join(
        bytes(color(x, y) for x in range(w)) + bytes(stride - w)
        for y in reversed(range(h))
    )
    palette = b"".join(bytes([i, i, i, 0]) for i in range(256))
    offset = 54 + len(palette)
    header = struct.pack("<2sIHHI", b"BM", offset + len(pixels), 0, 0, offset)
    info = struct.pack("<IiiHHIIiiII", 40, w, h, 1, 8, 0, len(pixels), 0, 0, 256, 0)
    path.write_bytes(header + info + palette + pixels)


def write(directory, filename, obj):
    (directory / filename).write_text(json.dumps(obj, indent=2) + "\n", encoding="utf-8")


def pattern(x, y):
    if 12 < x < 38 and 18 < y < 35:
        return 230
    if 21 < x < 26 and 8 < y < 43:
        return 120
    if (x - 40) ** 2 + (y - 35) ** 2 < 64:
        return 80
    if 33 < x < 41 and 5 < y < 12:
        return 200
    return 18


SCRIPT = r"""using Cognex.VisionPro;
using Cognex.VisionPro.Dimensioning;
using Cognex.VisionPro.QuickBuild.Implementation.Internal;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;

public class CogToolBlockAdvancedScript : CogToolBlockAdvancedScriptBase
{
    private CogToolBlock block;

    public override void Initialize(CogToolGroup host)
    {
        base.Initialize(host);
        block = (CogToolBlock)host;
    }

    public override bool GroupRun(ref string message, ref CogToolResultConstants result)
    {
        block.Outputs["Distance"].Value = null;
        block.Outputs["MeasurementValid"].Value = false;
        var source = (CogInputImageTool)block.Tools["Image Source"];
        block.RunTool(source, ref message, ref result);
        var image = source.InputImage;
        if (image == null || image.Width <= 60 || image.Height <= 60)
            return false;
        var tool = (CogDistancePointPointTool)block.Tools["Measure"];
        tool.InputImage = image;
        tool.EndX = image.Width - 1;
        tool.EndY = image.Height - 1;
        block.RunTool(tool, ref message, ref result);
        if (tool.RunStatus.Result == CogToolResultConstants.Accept)
        {
            block.Outputs["Distance"].Value = tool.Distance;
            // Keep cached results on the missing frame so callers must respect execution and validity.
            block.Outputs["LatchedDistance"].Value = tool.Distance + (double)block.Inputs["CorrectionPx"].Value;
            block.Outputs["MeasurementValid"].Value = true;
            var report = (CogToolBlock)block.Tools["FrameMeasurement"];
            report.Outputs["Distance"].Value = tool.Distance;
            block.RunTool(report, ref message, ref result);
        }
        return false;
    }
}
"""


def create(directory):
    directory.mkdir(parents=True, exist_ok=False)
    sizes = [(64, 65), (66, 73), (32, 32)]
    leaves = ["first.bmp", "second.bmp", "short.bmp"]
    for leaf, size in zip(leaves, sizes):
        gray_bmp(directory / leaf, *size, lambda x, y: 30)
    gray_bmp(directory / "pattern.bmp", 64, 64, pattern)
    write(directory, "images.json", {"schemaVersion": 1, "images": [{"path": leaf} for leaf in [*leaves, leaves[0]]]})
    write(directory, "training-images.json", {"schemaVersion": 1, "images": [{"path": "pattern.bmp"}]})
    (directory / "group.cs").write_bytes(SCRIPT.encode("utf-8"))
    geo = {
        "schemaVersion": 1,
        "host": {"job": "MeasureJob", "name": "Geometry"},
        "acquisition": {"manifest": "images.json"},
        "nodes": [
            {"id": "distance", "template": "CogDistancePointPointTool", "name": "Measure", "set": {"StartX": 60, "StartY": 60}},
            {"id": "fit", "template": "CogFitLineTool", "name": "InstanceTemplate"},
            {"id": "report", "template": "CogToolBlock.vtt", "name": "FrameMeasurement"},
        ],
        "terminals": [
            {"name": "CorrectionPx", "direction": "input", "type": "double", "value": 0.0},
            {"name": "Distance", "direction": "output", "type": "double"},
            {"name": "LatchedDistance", "direction": "output", "type": "double"},
            {"name": "MeasurementValid", "direction": "output", "type": "bool"},
            {"host": "report", "name": "Distance", "direction": "output", "type": "double"},
        ],
        "script": {"path": "group.cs", "sha256": hashlib.sha256(SCRIPT.encode()).hexdigest()},
    }
    write(directory, "geometry.json", geo)
    linked_distance = {
        "schemaVersion": 1,
        "host": {"job": "LinkedJob", "name": "LinkedBlock"},
        "acquisition": {"manifest": "images.json"},
        "nodes": [{"id": "distance", "name": "Measure", "template": "CogDistancePointPointTool",
                   "set": {"StartX": 10, "StartY": 10, "EndX": 16, "EndY": 18}}],
        "terminals": [{"name": "Distance", "direction": "output", "type": "double"}],
        "links": [
            {"from": {"node": "$image", "member": "InputImage"}, "to": {"node": "distance", "member": "InputImage"}},
            {"from": {"node": "distance", "member": "Distance"}, "to": {"node": "$root", "direction": "output", "terminal": "Distance"}},
        ],
    }
    write(directory, "native-links.json", linked_distance)
    train = {
        "schemaVersion": 1,
        "host": {"job": "Locate", "name": "NativeTraining"},
        "acquisition": {"manifest": "training-images.json"},
        "nodes": [
            {"id": "pat", "template": "CogPMAlignTool", "set": {
                "Pattern.TrainAlgorithm": "PatQuick",
                "Pattern.TrainMode": "Image",
                "Pattern.TrainRegion": {"$type": "Cognex.VisionPro.CogRectangle", "set": {"X": 6, "Y": 6, "Width": 47, "Height": 44}},
                "Pattern.Origin": {"$type": "Cognex.VisionPro.CogTransform2DLinear", "set": {"TranslationX": 24, "TranslationY": 24}},
                "RunParams.AcceptThreshold": 0.4,
            }},
        ],
        "links": [{"from": {"node": "$image", "member": "InputImage"}, "to": {"node": "pat", "member": "InputImage"}}],
        "assets": {"exemplar": {"path": "pattern.bmp"}},
        "prepare": [
            {"node": "pat", "action": "load-image", "member": "Pattern.TrainImage", "asset": "exemplar"},
            {"node": "pat", "action": "call", "member": "Pattern", "method": "Train"},
            {"node": "pat", "action": "assert", "member": "Pattern.Trained", "equals": True},
        ],
    }
    write(directory, "training.json", train)
    values = [5, 13, None, 5]
    checks = [{"id": f"distance-{i}", "frame": i, "path": "/outputs/Distance", "equals": value}
              for i, value in enumerate(values)]
    checks.extend({"id": f"execution-{i}", "frame": i, "tool": "Measure", "path": "/executions", "equals": int(value is not None)}
                  for i, value in enumerate(values))
    checks.extend({"id": f"iteration-{i}", "frame": i, "path": "/iterations", "equals": 1} for i in range(4))
    write(directory, "checks.json", {"schemaVersion": 1, "checks": checks})


if __name__ == "__main__":
    create(Path(sys.argv[1]).resolve())
