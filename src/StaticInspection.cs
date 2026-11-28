using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Vpp
{
    internal sealed class StaticInspection
    {
        private static readonly Regex ScriptText = new Regex(@"\b(?:GroupRun|ModifyLastRunRecord|CogToolBlockAdvancedScript|CogJobScript|CogToolGroupScript|CogToolBlockSimpleScript|RunTool)\b", RegexOptions.CultureInvariant);
        private readonly Nrbf stream;
        private readonly string output;
        private readonly List<object> tools = new List<object>();
        private readonly List<object> bindings = new List<object>();
        private readonly List<object> jobs = new List<object>();
        private readonly List<object> scripts = new List<object>();
        private readonly HashSet<int> visited = new HashSet<int>();
        private readonly HashSet<int> scriptIds = new HashSet<int>();
        private readonly Dictionary<int, string> paths = new Dictionary<int, string>();
        private readonly List<string> warnings = new List<string>();
        private readonly List<Tuple<Nrbf.Node, Nrbf.Node>> bindingNodes = new List<Tuple<Nrbf.Node, Nrbf.Node>>();

        private StaticInspection(Nrbf stream, string output) { this.stream = stream; this.output = output; }

        internal static Dictionary<string, object> Read(string input, string output)
        {
            input = Data.Existing(input);
            string hash = Data.Hash(input);
            Directory.CreateDirectory(output);
            Dictionary<string, object> answer;
            try
            {
                using (var file = File.OpenRead(input))
                {
                    if (file.ReadByte() == 0)
                    {
                        file.Position = 0;
                        var inspection = new StaticInspection(Nrbf.Decode(file), output);
                        answer = inspection.Structure();
                    }
                    else
                    {
                        file.Position = 0;
                        answer = XmlInspection(file);
                    }
                }
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is XmlException) && !(error is ArgumentException) && !(error is FormatException))
                    throw;
                answer = Data.Object("format", "unknown-or-partial", "coverage", "partial", "parsed", false, "rootType", null,
                    "warnings", new[] { error.Message }, "jobs", new object[0], "tools", new object[0], "bindings", new object[0],
                    "scripts", new object[0], "externalIoEnabled", null);
            }
            answer["schemaVersion"] = 1;
            answer["mode"] = "saved-state";
            answer["input"] = input;
            answer["inputSha256"] = hash;
            answer["ran"] = false;
            Data.CheckHash(input, hash);
            Data.Write(Path.Combine(output, "inspection.json"), answer);
            return answer;
        }

        private static Dictionary<string, object> XmlInspection(Stream file)
        {
            using (var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 32 * 1024 * 1024 }))
            {
                var root = XDocument.Load(reader).Root;
                if (root == null) throw new InvalidDataException("Empty XML persistence.");
                var types = root.DescendantsAndSelf().Where(e => IsTool(e.Name.LocalName) || e.Name.LocalName.EndsWith("CogJob", StringComparison.Ordinal)
                    || e.Name.LocalName.EndsWith("CogJobManager", StringComparison.Ordinal))
                    .Take(4096).Select(e => Data.Object("type", e.Name.LocalName, "element", e.Name.ToString())).ToArray();
                return Data.Object("format", "xml", "coverage", "partial", "parsed", true, "rootType", root.Name.ToString(),
                    "jobs", new object[0], "tools", types, "bindings", new object[0], "scripts", new object[0], "externalIoEnabled", null,
                    "warnings", new[] { "XML element inventory. Full XML hierarchy and bindings require SDK readback." });
            }
        }

        private Dictionary<string, object> Structure()
        {
            object raw;
            stream.Records.TryGetValue(stream.Root, out raw);
            var root = raw as Nrbf.Node;
            var all = stream.Records.Values.OfType<Nrbf.Node>().ToArray();
            if (root == null) warnings.Add("No recognized class root.");
            string rootType = root == null ? null : root.Type;
            if (rootType != null && rootType.EndsWith(".CogJobManager", StringComparison.Ordinal))
            {
                var set = Objects(root, IsJob, new[] { "Jobs", "JobList", "JobCollection", "JobsCollection" });
                if (set.Length == 0)
                {
                    set = all.Where(n => IsJob(n.Type)).ToArray();
                    if (set.Length != 0) warnings.Add("Job collection inferred from job records.");
                }
                for (int i = 0; i < set.Length; ++i) ReadJob(set[i], i);
            }
            else if (rootType != null && IsJob(rootType)) ReadJob(root, 0);
            else if (rootType != null && IsTool(rootType)) Visit(root, "$root", "$root/" + Name(root));
            else warnings.Add("Unsupported top-level object. See inventory for identifiable records.");
            foreach (var tool in all.Where(item => IsTool(item.Type) && !visited.Contains(item.Id)
                && !item.Type.EndsWith(".CogToolBlockTerminal", StringComparison.Ordinal)))
            {
                if (paths.ContainsKey(tool.Id)) continue;
                Visit(tool, null, "$unassigned/" + Name(tool) + "@" + tool.Id);
            }
            if (tools.OfType<Dictionary<string, object>>().Any(row => Data.Text(row, "path").StartsWith("$unassigned/", StringComparison.Ordinal)))
                warnings.Add("Some tools could not be assigned to an explicit parent.");
            foreach (var tuple in bindingNodes) DecodeBinding(tuple.Item1, tuple.Item2);
            foreach (var item in all.Where(n => n.Type.EndsWith(".CogDataBinding", StringComparison.Ordinal) || n.Type.EndsWith(".CogVTLink", StringComparison.Ordinal)))
                if (!bindingNodes.Any(pair => pair.Item2.Id == item.Id)) DecodeBinding(null, item);
            foreach (var item in all.Where(n => n.Type.EndsWith(".CogScriptSupport", StringComparison.Ordinal)))
                if (!scriptIds.Contains(item.Id)) SaveScripts(item, "$unassigned");
            bool? external = FileFlags(root, all);
            var summary = Data.Object("format", "nrbf", "coverage", warnings.Count == 0 ? "recognized" : "partial", "parsed", true,
                "rootType", rootType, "objectCount", stream.Records.Count, "libraries", stream.Libraries.Values.ToArray(), "warnings", warnings,
                "jobs", jobs, "tools", tools, "bindings", bindings, "scripts", scripts, "externalIoEnabled", external);
            return summary;
        }

        private static bool IsJob(string type) { return type.EndsWith(".CogJob", StringComparison.Ordinal); }

        private static bool IsTool(string type)
        {
            int position = type.LastIndexOf('.');
            string name = type.Substring(position + 1);
            return type.StartsWith("Cognex.VisionPro.", StringComparison.Ordinal) && (name.EndsWith("Tool", StringComparison.Ordinal)
                || name == "CogToolBlock" || name == "CogToolGroup" || name == "CogToolBlockTerminal");
        }

        private static string Clean(string field)
        {
            int sep = field.LastIndexOf('+');
            return (sep < 0 ? field : field.Substring(sep + 1)).TrimStart('_');
        }

        private object Field(Nrbf.Node node, params string[] names)
        {
            if (node == null) return null;
            foreach (string name in names)
            {
                foreach (var pair in node.Fields)
                    if (Data.Same(Clean(pair.Key), name) || Data.Same(Clean(pair.Key), "m" + name))
                        return stream.Resolve(pair.Value);
            }
            return null;
        }

        private string Name(Nrbf.Node node)
        {
            foreach (string field in new[] { "ToolName", "Name", "JobName" })
            {
                string raw = Field(node, field) as string;
                if (!String.IsNullOrWhiteSpace(raw)) return raw;
            }
            return node.Type.Substring(node.Type.LastIndexOf('.') + 1) + "@" + node.Id;
        }

        private Nrbf.Node[] Objects(Nrbf.Node node, Func<string, bool> matches, string[] keys)
        {
            var found = new List<Nrbf.Node>();
            var seen = new HashSet<int>();
            foreach (string key in keys) FindObjects(Field(node, key), matches, seen, found, 0);
            return found.ToArray();
        }

        private void FindObjects(object value, Func<string, bool> matches, HashSet<int> seen, List<Nrbf.Node> result, int depth)
        {
            if (depth > 6 || value == null) return;
            var node = value as Nrbf.Node;
            if (node != null && seen.Add(node.Id))
            {
                if (matches(node.Type)) { result.Add(node); return; }
                foreach (string key in new[] { "InnerList", "List", "Items", "Array", "Values", "Collection", "Data", "Tools", "Jobs" })
                    FindObjects(Field(node, key), matches, seen, result, depth + 1);
            }
            var list = value as List<object>;
            if (list != null) foreach (object item in list.Take(8192)) FindObjects(stream.Resolve(item), matches, seen, result, depth + 1);
        }

        private void ReadJob(Nrbf.Node job, int index)
        {
            string path = "Job[" + index + "]:" + Name(job);
            paths[job.Id] = path;
            var root = Objects(job, IsTool, new[] { "VisionTool", "ToolGroup", "VisionToolRoot", "Tool" }).FirstOrDefault();
            var input = Field(job, "AcqFifo", "Acquisition", "AcqFifoObject") as Nrbf.Node;
            jobs.Add(Data.Object("id", job.Id, "path", path, "name", Name(job),
                "acquisition", input == null ? null : input.Type, "savedInput", Field(input, "Filename") as string));
            var acquisitionTool = input == null ? null : Objects(input, IsTool, new[] { "ImageFileTool", "FileTool" }).FirstOrDefault();
            if (acquisitionTool != null) Visit(acquisitionTool, path, path + "/Acquisition/" + Name(acquisitionTool));
            if (root != null) Visit(root, path, path + "/" + Name(root));
            else warnings.Add(path + " root was not linked in the persistence records.");
            SaveScripts(job, path);
        }

        private void Visit(Nrbf.Node node, string parent, string path)
        {
            if (!visited.Add(node.Id)) return;
            paths[node.Id] = path;
            var inputs = Ports(node, path, "Inputs");
            var outputs = Ports(node, path, "Outputs");
            tools.Add(Data.Object("id", node.Id, "path", path, "parent", parent, "type", node.Type, "name", Name(node),
                "inputs", inputs, "outputs", outputs, "savedScalars", ScrapeScalars(node)));
            foreach (var link in Objects(node, t => t.EndsWith(".CogDataBinding", StringComparison.Ordinal),
                new[] { "DataBindings", "Bindings", "DataBindingCollection" }))
                bindingNodes.Add(Tuple.Create(node, link));
            SaveScripts(node, path);
            var children = Objects(node, IsTool, new[] { "Tools", "OwnedTools", "ChildTools", "ToolCollection", "ToolList" });
            foreach (var child in children)
            {
                if (!child.Type.EndsWith(".CogToolBlockTerminal", StringComparison.Ordinal))
                    Visit(child, path, path + "/" + Name(child));
            }
        }

        private object[] Ports(Nrbf.Node node, string path, string direction)
        {
            return Objects(node, t => t.EndsWith(".CogToolBlockTerminal", StringComparison.Ordinal), new[] { direction, direction + "Collection" }).Select(port =>
            {
                paths[port.Id] = path + "/" + direction + "/" + Name(port);
                visited.Add(port.Id);
                foreach (var binding in Objects(port, t => t.EndsWith(".CogDataBinding", StringComparison.Ordinal), new[] { "DataBindings", "Bindings" }))
                    bindingNodes.Add(Tuple.Create(port, binding));
                object type = Field(port, "ValueType", "Type");
                return (object)Data.Object("name", Name(port), "id", Field(port, "ID") as string, "savedScalars", ScrapeScalars(port),
                    "valueType", type is string ? type : Field(type as Nrbf.Node, "Data", "Name", "TypeName"),
                    "path", paths[port.Id]);
            }).ToArray();
        }

        private Dictionary<string, object> ScrapeScalars(Nrbf.Node node)
        {
            var fields = Data.Object();
            foreach (var row in node.Fields)
            {
                string key = Clean(row.Key);
                object value = stream.Resolve(row.Value);
                string text = value as string;
                if (value == null || value is bool || value is int || value is long || value is double || value is float || (text != null && text.Length <= 256))
                {
                    if (value is double && (Double.IsInfinity((double)value) || Double.IsNaN((double)value)) ||
                        value is float && (Single.IsInfinity((float)value) || Single.IsNaN((float)value)))
                        value = value.ToString();
                    fields[key] = value;
                }
            }
            return fields;
        }

        private void DecodeBinding(Nrbf.Node owner, Nrbf.Node binding)
        {
            var from = Field(binding, "Source", "SourceTool", "SourceObject") as Nrbf.Node;
            var to = Field(binding, "Destination", "DestinationTool", "DestinationObject") as Nrbf.Node ?? owner;
            bindings.Add(Data.Object("id", binding.Id, "type", binding.Type,
                "source", Lookup(from), "sourceMember", Field(binding, "SourcePath", "SourceMember") as string,
                "destination", Lookup(to), "destinationMember", Field(binding, "DestinationPath", "DestinationMember") as string,
                "savedScalars", ScrapeScalars(binding)));
        }

        private string Lookup(Nrbf.Node node)
        {
            string path;
            return node == null ? null : (paths.TryGetValue(node.Id, out path) ? path : Name(node));
        }

        private void SaveScripts(Nrbf.Node node, string path)
        {
            var candidates = node.Type.EndsWith(".CogScriptSupport", StringComparison.Ordinal) ? new[] { node } :
                Objects(node, t => t.EndsWith(".CogScriptSupport", StringComparison.Ordinal), new[] { "Script", "JobScript", "ScriptSupport" });
            foreach (var script in candidates)
            {
                if (!scriptIds.Add(script.Id)) continue;
                string source = Field(script, "Source", "UserSource", "SourceCode", "Code") as string;
                if (String.IsNullOrWhiteSpace(source))
                    source = script.Fields.Select(p => stream.Resolve(p.Value) as string)
                        .Where(s => s != null && ScriptText.IsMatch(s)).OrderByDescending(s => s.Length).FirstOrDefault();
                if (String.IsNullOrWhiteSpace(source)) continue;
                string leaf = "saved-script-" + (scripts.Count + 1).ToString("D3") + ".txt";
                string target = Path.Combine(output, leaf);
                File.WriteAllText(target, source, Data.Utf8);
                scripts.Add(Data.Object("id", script.Id, "host", path, "file", leaf, "sha256", Data.Hash(target)));
            }
        }

        private static bool? FileFlags(Nrbf.Node root, Nrbf.Node[] nodes)
        {
            var flags = nodes.Where(n => n == root || n.Type.IndexOf("QuickBuild.", StringComparison.Ordinal) >= 0)
                .SelectMany(n => n.Fields).Where(p => new[] { "IOEnable", "IOEnabled", "EnableIO", "ExternalIOEnabled" }
                    .Any(k => Data.Same(Clean(p.Key), k) || Data.Same(Clean(p.Key), "m" + k)) && p.Value is bool)
                .Select(p => (bool)p.Value).ToArray();
            return flags.Length == 0 ? (bool?)null : flags.Any(value => value);
        }
    }
}
