using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;

namespace Vpp
{
    internal sealed class ToolNode
    {
        internal string Path;
        internal string Parent;
        internal ICogTool Tool;

        internal static void Walk(ICogTool tool, string path, string parent, List<ToolNode> ordered)
        {
            if (tool == null) return;
            ordered.Add(new ToolNode { Tool = tool, Path = path, Parent = parent });
            var group = tool as CogToolGroup;
            if (group != null)
                foreach (ICogTool child in group.Tools) Walk(child, path + "/" + child.Name, path, ordered);
        }

        internal static List<ToolNode> Walk(ICogTool tool, string prefix)
        {
            var list = new List<ToolNode>();
            if (tool != null) Walk(tool, prefix + "/" + tool.Name, prefix, list);
            return list;
        }
    }

    internal static class Observation
    {
        private static readonly string[] Shape = { "X", "Y", "CenterX", "CenterY", "CenterOfMassX", "CenterOfMassY", "TranslationX",
            "TranslationY", "StartX", "StartY", "EndX", "EndY", "Width", "Height", "Radius", "InnerRadius", "OuterRadius", "NumPoints",
            "Rotation", "Angle", "AngleStart", "AngleSpan", "Skew", "SideXLength", "SideYLength", "SelectedSpaceName", "Scale", "Scaling",
            "Area", "Distance", "Length", "Min", "Max", "Mean", "Variance", "StdDev", "NumSamples", "RadiusX", "RadiusY",
            "Accepted", "Score", "Found", "Contrast", "NumberOfPoints", "Trained", "TrainAlgorithm", "FitError" };

        private static readonly string[] DefaultMembers = { "InputImage", "OutputImage", "Region", "SearchRegion", "ExpectedCircularArc",
            "ExpectedLineSegment", "RunParams.NumPoints", "RunParams.NumCalipers", "RunParams.AcceptThreshold", "Pattern.Trained",
            "RunParams.UnfixturedFromFixturedTransform", "Distance", "Angle", "Result", "Results" };

        internal static Dictionary<string, object> Selected(object value, IEnumerable<string> names, bool ignoreMissing = true)
        {
            var data = Data.Object();
            foreach (string key in names)
            {
                try
                {
                    object part = Members.Get(value, key);
                    if (part != null || !ignoreMissing) data[key] = Describe(part);
                }
                catch (Exception e)
                {
                    if (!ignoreMissing) data[key] = Data.Object("unavailable", e.GetBaseException().Message);
                }
            }
            return data;
        }

        internal static object Describe(object value)
        {
            return Describe(value, 0);
        }

        private static object Describe(object value, int depth)
        {
            if (value == null || value is string || value is char || value is bool) return value;
            Type type = value.GetType();
            if (type.IsEnum) return value.ToString();
            if (Members.IsNumeric(type))
            {
                if (value is double && (Double.IsNaN((double)value) || Double.IsInfinity((double)value))
                    || value is float && (Single.IsNaN((float)value) || Single.IsInfinity((float)value))) return value.ToString();
                return value;
            }
            var data = Data.Object("type", type.FullName);
            if (depth >= 3) return data;
            var image = value as ICogImage;
            if (image != null)
            {
                data["width"] = image.Width;
                data["height"] = image.Height;
                data["space"] = image.SelectedSpaceName;
                try
                {
                    var transform = image.GetTransform(image.SelectedSpaceName, "#");
                    var coordinates = new List<double[]>();
                    foreach (var unit in new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 0.0 }, new[] { 0.0, 1.0 } })
                    {
                        double x, y;
                        transform.MapPoint(unit[0], unit[1], out x, out y);
                        coordinates.Add(new[] { x, y });
                    }
                    if (coordinates.SelectMany(v => v).All(v => !Double.IsNaN(v) && !Double.IsInfinity(v)))
                        data["spaceOriginAndAxesInPixels"] = coordinates;
                }
                catch (Exception) { }
                return data;
            }
            foreach (string key in Shape)
            {
                object part = Members.TryGet(value, key);
                if (part != null && (part is bool || part is string || part.GetType().IsEnum || Members.IsNumeric(part.GetType())))
                    data[key] = Describe(part, depth + 1);
            }
            foreach (string key in new[] { "GetPose()", "GetCircle()", "GetLine()", "GetLineSegment()", "GetCircularArc()", "GetBlobs()" })
            {
                object part = Members.TryGet(value, key);
                if (part != null) data[key] = Describe(part, depth + 1);
            }
            object count = Members.TryGet(value, "Count");
            if (count is int)
            {
                data["count"] = count;
                var indexer = type.GetProperty("Item", new[] { typeof(int) });
                if (indexer != null)
                {
                    var items = new List<object>();
                    for (int i = 0; i < Math.Min((int)count, 64); i++)
                    {
                        try { items.Add(Describe(indexer.GetValue(value, new object[] { i }), depth + 1)); }
                        catch (Exception e) { items.Add(Data.Object("unavailable", e.GetBaseException().Message)); }
                    }
                    data["items"] = items;
                    if ((int)count > 64) data["truncated"] = true;
                }
            }
            return data;
        }

        internal static object Status(ICogRunStatus status)
        {
            if (status == null) return null;
            return Data.Object("result", status.Result.ToString(), "message", status.Message,
                "processingMs", Describe(status.ProcessingTime), "totalMs", Describe(status.TotalTime),
                "exception", status.Exception == null ? null : status.Exception.GetBaseException().Message);
        }

        internal static Dictionary<string, object> Snapshot(ToolNode node, Dictionary<string, string[]> selections)
        {
            var tool = node.Tool;
            var block = tool as CogToolBlock;
            Dictionary<string, object> detail = Selected(tool, DefaultMembers);
            string[] fields;
            if (selections.TryGetValue(node.Path, out fields) || selections.TryGetValue(tool.Name, out fields)
                || selections.TryGetValue(tool.GetType().FullName, out fields))
                detail["selected"] = Selected(tool, fields, false);
            var answer = Data.Object("name", tool.Name, "type", tool.GetType().FullName, "status", Status(tool.RunStatus), "values", detail);
            if (block != null) answer["outputs"] = ReadPorts(block.Outputs);
            return answer;
        }

        internal static Dictionary<string, object> ReadPorts(CogToolBlockTerminalCollection terminals)
        {
            var output = Data.Object();
            foreach (CogToolBlockTerminal terminal in terminals) output.Add(terminal.Name, Describe(terminal.Value));
            return output;
        }

        internal static object[] PortDefinitions(CogToolBlockTerminalCollection terminals)
        {
            return terminals.Cast<CogToolBlockTerminal>().Select(port => (object)Data.Object("name", port.Name,
                "id", port.ID, "valueType", port.ValueType.FullName, "value", Describe(port.Value))).ToArray();
        }

        internal static void ReadRecord(ICogRecord record, string parent, List<object> rows, List<object> graphics, int depth = 0)
        {
            if (record == null || depth > 24 || rows.Count >= 10000) return;
            string key = parent + "/" + record.RecordKey;
            object content = record.Content;
            rows.Add(Data.Object("key", key, "type", content == null ? null : content.GetType().FullName,
                "usage", record.RecordUsage.ToString()));
            var graphic = content as ICogGraphic;
            var group = content as CogGraphicCollection;
            if (graphic != null) AddGraphic(graphic, key, graphics);
            if (group != null)
                foreach (ICogGraphic item in group) AddGraphic(item, key, graphics);
            if (record.SubRecords != null)
                foreach (ICogRecord child in record.SubRecords) ReadRecord(child, key, rows, graphics, depth + 1);
        }

        private static void AddGraphic(ICogGraphic graphic, string key, List<object> graphs)
        {
            if (graphs.Count >= 20000) return;
            graphs.Add(Data.Object("key", key, "type", graphic.GetType().FullName, "fields",
                Selected(graphic, Shape.Concat(new[] { "Text", "Color", "LineWidthInScreenPixels", "SizeInScreenPixels" }))));
        }
    }
}
