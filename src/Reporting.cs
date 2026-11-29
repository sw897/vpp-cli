using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Vpp
{
    internal static class Reporting
    {
        private static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> data, string key)
        {
            return Data.List(data, key).Select(row => Data.Map(row, key + "[]"));
        }

        internal static Dictionary<string, object> Diagnose(Arguments request)
        {
            var inspection = Data.Read(Path.Combine(request.Input, "inspection.json"));
            Data.Version(inspection, "inspection");
            string sdkPath = Path.Combine(request.Input, "sdk-inspection.json");
            string structureFile = Path.Combine(request.Input, "inspection.json");
            string hash = Data.RequireText(inspection, "inputSha256");
            if (File.Exists(sdkPath))
            {
                var native = Data.Read(sdkPath);
                if (!Data.Same(Data.RequireText(native, "inputSha256"), hash))
                    throw new CliException("EVIDENCE_PROJECT_MISMATCH", sdkPath);
                inspection = native;
                structureFile = sdkPath;
            }
            string runDir = request.Has("run") ? Path.GetFullPath(request.Get("run")) : null;
            var run = runDir == null ? Data.Object() : Data.Read(Path.Combine(runDir, "run.json"));
            if (runDir != null)
            {
                Data.Version(run, "run");
                if (!Data.Same(hash, Data.RequireText(run, "inputSha256")))
                    throw new CliException("EVIDENCE_PROJECT_MISMATCH", runDir);
            }
            var evidence = Data.Object();
            var doc = new StringBuilder();
            var toolList = Rows(inspection, "tools").ToArray();
            var edges = Rows(inspection, "bindings").ToArray();
            var frames = Rows(run, "frames").ToArray();
            doc.AppendLine("# VPP 工程证据").AppendLine()
                .AppendLine("- VPP SHA-256 " + hash)
                .AppendLine("- 结构来源 " + Data.Text(inspection, "mode"))
                .AppendLine("- 跑图覆盖 " + (runDir == null ? "尚未跑图" : frames.Length + " 帧" + (Data.Flag(run, "complete") ? "" : "（部分完成）")))
                .AppendLine().AppendLine("## 工具与输入/输出端口").AppendLine()
                .AppendLine("| 证据 | 工具或端口 | 类型 |").AppendLine("|---|---|---|");
            for (int i = 0; i < toolList.Length; ++i)
            {
                var tool = toolList[i];
                string id = "EV-T" + i.ToString("D4");
                string path = Data.Text(tool, "path", Data.Text(tool, "type", ""));
                evidence.Add(id, Data.Object("kind", "tool", "path", path, "record", tool, "origin", structureFile, "index", i));
                doc.AppendLine("| " + id + " | " + Data.Markdown(path) + " | " + Data.Markdown(Data.Text(tool, "type")) + " |");
                AddPorts(tool, "inputs", path, id + "-I", evidence, doc);
                AddPorts(tool, "outputs", path, id + "-O", evidence, doc);
            }
            doc.AppendLine().AppendLine("## 显式连线").AppendLine().AppendLine("| 证据 | 来源 | 目标 |").AppendLine("|---|---|---|");
            for (int i = 0; i < edges.Length; ++i)
            {
                string id = "EV-L" + i.ToString("D4");
                var edge = edges[i];
                evidence.Add(id, Data.Object("kind", "binding", "record", edge, "origin", structureFile, "index", i));
                doc.AppendLine("| " + id + " | " + Endpoint(edge, "source") + " | " + Endpoint(edge, "destination") + " |");
            }
            int scriptNo = 0;
            foreach (var script in Rows(inspection, "scripts"))
            {
                string leaf = Data.RequireText(script, "file");
                string path = Child(request.Input, leaf);
                Data.CheckHash(path, Data.Text(script, "sha256"));
                string id = "EV-S" + (scriptNo++).ToString("D4");
                evidence.Add(id, Data.Object("kind", "script", "path", path, "sha256", Data.Text(script, "sha256"),
                    "host", Data.Text(script, "host"), "lines", File.ReadLines(path, Data.Utf8).Count()));
            }
            if (runDir != null)
            {
                doc.AppendLine().AppendLine("## 逐帧执行").AppendLine()
                    .AppendLine("| 证据 | 输入 | 工具调用次数 |").AppendLine("|---|---|---|");
                foreach (var frame in frames)
                {
                    int number = Data.Integer(Data.Get(frame, "sequence"), 0, 100000, "sequence");
                    string folder = Child(runDir, Data.RequireText(frame, "directory"));
                    string trace = Path.Combine(folder, "trace.json");
                    object raw = Data.Parse(File.ReadAllText(trace, Data.Utf8));
                    var events = raw as object[];
                    if (events == null || events.Length != Convert.ToInt32(Data.Get(frame, "events"), Data.Invariant))
                        throw new CliException("EVIDENCE_TRACE_COUNT", trace);
                    string id = "EV-F" + number.ToString("D4");
                    evidence.Add(id, Data.Object("kind", "frame", "path", Path.Combine(folder, "frame.json"), "image", Data.Text(frame, "image"),
                        "imageSha256", Data.Text(frame, "imageSha256"), "trace", trace, "outputs", Data.MapAt(frame, "outputs")));
                    doc.AppendLine("| " + id + " | " + Data.Markdown(Path.GetFileName(Data.Text(frame, "image"))) + " | " + events.Length + " |");
                    for (int j = 0; j < events.Length; ++j)
                    {
                        var row = Data.Map(events[j], "trace[]");
                        if (!Equal(Data.Get(row, "frame"), number) || !Equal(Data.Get(row, "event"), j))
                            throw new CliException("EVIDENCE_TRACE_ORDER", trace + " event " + j);
                        evidence.Add(id + "-" + j.ToString("D4"), Data.Object("kind", "event", "path", trace, "index", j,
                            "tool", Data.Text(row, "path"), "frame", number));
                    }
                }
            }
            string evidenceFile = Path.Combine(request.Out, "evidence.json");
            Data.Write(evidenceFile, Data.Object("schemaVersion", 1, "inputSha256", hash, "inspectionDir", request.Input, "runDir", runDir,
                "items", evidence));
            string report = Path.Combine(request.Out, "diagnosis.md");
            File.WriteAllText(report, doc.ToString(), Data.Utf8);
            string diagram = Path.Combine(request.Out, "structure.mmd");
            File.WriteAllText(diagram, Diagram(toolList, edges), Data.Utf8);
            string handoff = request.Has("notes") ? Assemble(request, hash, evidence, report) : null;
            return Data.Object("inputSha256", hash, "evidence", evidenceFile, "records", evidence.Count,
                "framesIndexed", frames.Length, "report", report, "diagram", diagram, "handoff", handoff);
        }

        private static string Child(string root, string leaf)
        {
            if (leaf != Path.GetFileName(leaf) || leaf == "." || leaf == "..")
                throw new CliException("EVIDENCE_PATH", leaf);
            return Path.Combine(root, leaf);
        }

        private static string Endpoint(Dictionary<string, object> edge, string side)
        {
            string node = Data.Text(edge, side, "未解析");
            string member = Data.Text(edge, side + "Member");
            return Data.Markdown(node + (member == null ? "" : "." + member));
        }

        private static void AddPorts(Dictionary<string, object> tool, string side, string path, string id, Dictionary<string, object> evidence, StringBuilder doc)
        {
            int index = 0;
            foreach (var port in Rows(tool, side))
            {
                string reference = id + (index++).ToString("D3");
                string name = Data.Text(port, "name");
                string full = path + "/" + side + "/" + name;
                evidence.Add(reference, Data.Object("kind", "terminal", "path", full, "record", port));
                string type = Data.Get(port, "valueType") as string;
                doc.AppendLine("| " + reference + " | " + Data.Markdown(full) + " | " + Data.Markdown(type) + " |");
            }
        }

        private static string Diagram(Dictionary<string, object>[] tools, Dictionary<string, object>[] edges)
        {
            var text = new StringBuilder("flowchart LR" + Environment.NewLine);
            var lookup = new Dictionary<string, string>(StringComparer.Ordinal);
            var ports = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in tools)
            {
                string path = Data.Text(row, "path");
                if (path == null || lookup.ContainsKey(path)) continue;
                string id = DiagramNode(text, lookup, path, Data.Text(row, "name", path));
                string parent, p = Data.Text(row, "parent");
                if (p != null && lookup.TryGetValue(p, out parent)) text.AppendLine("    " + parent + " -.- " + id);
                foreach (string side in new[] { "Inputs", "Outputs" })
                foreach (var port in Rows(row, side.ToLowerInvariant()))
                {
                    string name = Data.Text(port, "name");
                    string terminalId = Data.Get(port, "id") as string;
                    if (name == null) continue;
                    string terminalPath = path + "/" + side + "/" + name;
                    ports[terminalPath] = name;
                    if (terminalId != null) ports[path + "/" + side + "/" + terminalId] = name;
                }
            }
            for (int i = 0; i < edges.Length; ++i)
            {
                var edge = edges[i];
                string from = DiagramEndpoint(text, lookup, ports, Data.Text(edge, "source"), Data.Text(edge, "sourceMember"));
                string to = DiagramEndpoint(text, lookup, ports, Data.Text(edge, "destination"), Data.Text(edge, "destinationMember"));
                if (from != null && to != null)
                    text.AppendLine("    " + from + " -->|\"EV-L" + i.ToString("D4") + "\"| " + to);
            }
            return text.ToString();
        }

        private static string DiagramNode(StringBuilder text, Dictionary<string, string> lookup, string path, string label)
        {
            string id;
            if (lookup.TryGetValue(path, out id)) return id;
            id = "T" + lookup.Count;
            lookup.Add(path, id);
            text.AppendLine("    " + id + "[\"" + Mermaid(label) + "\"]");
            return id;
        }

        private static string DiagramEndpoint(StringBuilder text, Dictionary<string, string> lookup, Dictionary<string, string> ports,
            string path, string member)
        {
            if (path == null) return null;
            string node;
            if (lookup.TryGetValue(path, out node)) return node;
            if (path.EndsWith("/Acquisition", StringComparison.Ordinal))
                return DiagramNode(text, lookup, path, "图像采集");
            foreach (string side in new[] { "/Inputs/", "/Outputs/" })
            {
                int index = (path + "/").LastIndexOf(side, StringComparison.Ordinal);
                if (index < 0) continue;
                string host = path.Substring(0, index);
                if (!lookup.TryGetValue(host, out node)) return null;
                string name = index + side.Length < path.Length ? path.Substring(index + side.Length) : null;
                if (name == null && member != null)
                {
                    var match = Regex.Match(member, @"^Item\[""([^""]+)""\]\.Value$");
                    string portName;
                    if (match.Success && ports.TryGetValue(host + side + match.Groups[1].Value, out portName))
                        name = portName;
                }
                if (name == null) return node;
                string portPath = host + side + name;
                bool knownPort = lookup.ContainsKey(portPath);
                string terminal = DiagramNode(text, lookup, portPath, side.Trim('/') + " " + name);
                if (!knownPort) text.AppendLine("    " + node + " -.- " + terminal);
                return terminal;
            }
            return null;
        }

        private static string Mermaid(string name)
        {
            return name.Replace("\"", "#quot;").Replace("[", "&#91;").Replace("]", "&#93;").Replace("\r", " ").Replace("\n", " ");
        }

        private static string Assemble(Arguments request, string hash, Dictionary<string, object> evidence, string report)
        {
            string notes = File.ReadAllText(Data.Existing(request.Get("notes")), Data.Utf8);
            var header = Regex.Match(notes, @"(?m)^<!-- vpp-sha256: ([a-fA-F0-9]{64}) -->\r?$");
            if (!header.Success || !Data.Same(header.Groups[1].Value, hash))
                throw new CliException("NOTES_PROJECT_MISMATCH", "Notes need a matching <!-- vpp-sha256: SHA256 --> line.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in Regex.Matches(notes, @"\[(EV-[A-Z0-9-]+)(?:#L([1-9][0-9]*))?\]"))
            {
                string id = match.Groups[1].Value;
                var line = match.Groups[2];
                if (!evidence.ContainsKey(id)) throw NoteError(notes, match.Index, "references missing evidence " + id + ".");
                var item = Data.Map(evidence[id], id);
                if (line.Success && (Data.Text(item, "kind") != "script" ||
                    Data.Integer(line.Value, 1, Int32.MaxValue, "script line") > (int)item["lines"]))
                    throw NoteError(notes, match.Index, "references an unavailable script line in " + id + ".");
                seen.Add(id);
            }
            if (seen.Count == 0) throw new CliException("NOTES_REFERENCE", "Add at least one [EV-...] citation.");
            var output = new StringBuilder(notes.TrimEnd());
            output.AppendLine().AppendLine().AppendLine("## 证据入口").AppendLine()
                .AppendLine("[工程结构与逐帧索引](diagnosis.md) · [机器可读证据](evidence.json) · [工程关系图](structure.mmd)").AppendLine();
            foreach (string id in seen.OrderBy(v => v, StringComparer.Ordinal))
            {
                var entry = Data.Map(evidence[id], id);
                string pointer = Data.Text(entry, "path", Data.Text(entry, "host", "工程结构取证"));
                output.AppendLine("- " + id + " · " + Data.Text(entry, "kind") + " · " + Data.Markdown(pointer));
            }
            string path = Path.Combine(request.Out, "handoff.md");
            File.WriteAllText(path, output.ToString(), Data.Utf8);
            return path;
        }

        private static CliException NoteError(string text, int offset, string detail)
        {
            return new CliException("NOTES_REFERENCE", "Line " + (text.Take(offset).Count(c => c == '\n') + 1) + " " + detail);
        }

        internal static Dictionary<string, object> Verify(Arguments request)
        {
            var run = Data.Read(Path.Combine(request.Input, "run.json"));
            Data.Version(run, "run");
            var expected = Data.Read(Data.Existing(request.Required("expect")));
            Data.Version(expected, "checks");
            string hash = Data.RequireText(run, "inputSha256");
            string expectedHash = Data.Text(expected, "inputSha256");
            if (expectedHash != null && !Data.Same(expectedHash, hash))
                throw new CliException("EVIDENCE_PROJECT_MISMATCH", "The assertion file names a different VPP.");
            var frames = Rows(run, "frames").ToArray();
            var frameMap = frames.ToDictionary(f => Data.Integer(Data.Get(f, "sequence"), 0, 100000, "sequence"));
            var verdicts = new List<Dictionary<string, object>>();
            foreach (var check in Rows(expected, "checks"))
            {
                string id = Data.RequireText(check, "id");
                var rawFrame = Data.Get(check, "frame");
                object target = run;
                if (rawFrame != null)
                {
                    var idx = Data.Integer(rawFrame, 0, 100000, "checks[].frame");
                    target = frameMap.ContainsKey(idx) ? frameMap[idx] : null;
                }
                string tool = Data.Text(check, "tool");
                if (tool != null)
                {
                    var matches = target == null ? new Dictionary<string, object>[0] : Rows(Data.Map(target, "frame"), "tools")
                        .Where(t => Data.Text(t, "path") == tool || Data.Text(t, "path", "").EndsWith("/" + tool, StringComparison.Ordinal)).ToArray();
                    target = matches.Length == 1 ? matches[0] : null;
                }
                string pointer = Data.RequireText(check, "path");
                object actual;
                bool available = Pointer(target, pointer, out actual);
                bool observe = Data.Flag(check, "observe");
                bool pass = available;
                if (check.ContainsKey("exists")) pass = available == Data.Flag(check, "exists");
                if (check.ContainsKey("equals")) pass = pass && Equal(actual, check["equals"]);
                if (check.ContainsKey("min") || check.ContainsKey("max"))
                {
                    double number;
                    pass = pass && actual != null && Double.TryParse(Convert.ToString(actual, Data.Invariant),
                        System.Globalization.NumberStyles.Float, Data.Invariant, out number) && !Double.IsNaN(number) &&
                        (!check.ContainsKey("min") || number >= Convert.ToDouble(check["min"], Data.Invariant)) &&
                        (!check.ContainsKey("max") || number <= Convert.ToDouble(check["max"], Data.Invariant));
                }
                if (!observe && !new[] { "exists", "equals", "min", "max" }.Any(check.ContainsKey))
                    throw new CliException("VERIFY_CONDITION", "No assertion in " + id);
                verdicts.Add(Data.Object("id", id, "frame", rawFrame, "tool", tool, "path", pointer, "available", available,
                    "actual", actual, "expected", check, "verdict", observe ? "observed" : (pass ? "passed" : "failed")));
            }
            if (verdicts.Count == 0) throw new CliException("VERIFY_EMPTY", "Provide at least one check.");
            int passed = verdicts.Count(v => (string)v["verdict"] == "passed");
            int failed = verdicts.Count(v => (string)v["verdict"] == "failed");
            bool complete = Data.Flag(run, "complete");
            var result = Data.Object("schemaVersion", 1, "inputSha256", hash, "status", complete && failed == 0 ? "ok" : "failed",
                "completeRun", complete, "passed", passed, "failed", failed, "observed", verdicts.Count - passed - failed, "checks", verdicts);
            Data.Write(Path.Combine(request.Out, "verification.json"), result);
            return result;
        }

        private static bool Pointer(object value, string pointer, out object answer)
        {
            answer = value;
            if (!pointer.StartsWith("/", StringComparison.Ordinal)) throw new CliException("VERIFY_POINTER", pointer);
            foreach (string part in pointer.Substring(1).Split('/'))
            {
                string key = part.Replace("~1", "/").Replace("~0", "~");
                var map = answer as Dictionary<string, object>;
                var list = answer as object[];
                int i;
                if (map != null && map.TryGetValue(key, out answer)) continue;
                if (list != null && Int32.TryParse(key, out i) && i >= 0 && i < list.Length) { answer = list[i]; continue; }
                answer = null;
                return false;
            }
            return true;
        }

        private static bool Equal(object one, object two)
        {
            if (Equals(one, two)) return true;
            if (one != null && two != null && IsNumber(one) && IsNumber(two))
                return Convert.ToDecimal(one, Data.Invariant) == Convert.ToDecimal(two, Data.Invariant);
            return one != null && two != null && Data.Json(one) == Data.Json(two);
        }

        private static bool IsNumber(object value)
        {
            return value is int || value is long || value is double || value is float || value is decimal;
        }
    }
}
