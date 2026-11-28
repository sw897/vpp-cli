using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.QuickBuild.Implementation;
using Cognex.VisionPro.QuickBuild.Implementation.Internal;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;

namespace Vpp
{
    internal sealed class ProjectBuilder
    {
        private readonly Dictionary<string, ICogTool> nodes = new Dictionary<string, ICogTool>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> assets = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<object> catalog = new List<object>();
        private readonly List<object> resources = new List<object>();
        private readonly List<object> actionLog = new List<object>();
        private readonly TemplateEntry[] templates = TemplateEntry.List();
        private readonly string directory;
        private readonly string output;
        private readonly string specification;
        private readonly Dictionary<string, object> spec;

        private ProjectBuilder(Arguments request)
        {
            specification = Data.Existing(request.Input);
            directory = Path.GetDirectoryName(specification);
            output = request.Out;
            spec = Data.Read(specification);
            Data.Version(spec, specification);
        }

        internal static Dictionary<string, object> Build(Arguments request)
        {
            return new ProjectBuilder(request).Save();
        }

        private Dictionary<string, object> Save()
        {
            var host = Data.MapAt(spec, "host");
            var acquisition = Data.MapAt(spec, "acquisition");
            if (Data.Text(acquisition, "mode", "files") != "files")
                throw new CliException("ACQUISITION_MODE", "This version builds file acquisition jobs.");
            string jobName = Name(Data.Text(host, "job", "OfflineJob"));
            string blockName = Name(Data.Text(host, "name", "Inspection"));
            string sourceName = Name(Data.Text(acquisition, "name", "Image Source"));
            string imageManifest = Data.Asset(directory, Data.RequireText(acquisition, "manifest"));
            var images = ImageInput.Read(imageManifest);
            var root = new CogToolBlock { Name = blockName, LastRunRecordEnable = CogUserToolLastRunRecordConstants.CompositeSubToolRecords };
            var source = new CogInputImageTool { Name = sourceName };
            root.Tools.Add(source);
            nodes.Add("$root", root);
            nodes.Add("$image", source);

            foreach (var asset in Data.MapAt(spec, "assets"))
            {
                var meta = Data.Map(asset.Value, "assets." + asset.Key);
                string path = Data.Asset(directory, Data.RequireText(meta, "path"));
                string hash = Data.Hash(path);
                var expected = Data.Text(meta, "sha256");
                if (expected != null && !Data.Same(hash, expected)) throw new CliException("INPUT_HASH_MISMATCH", path);
                assets.Add(asset.Key, path);
                resources.Add(Data.Object("id", asset.Key, "path", path, "sha256", hash));
            }
            foreach (var raw in Data.List(spec, "nodes")) AddNode(Data.Map(raw, "nodes[]"));
            foreach (var raw in Data.List(spec, "terminals")) AddTerminal(Data.Map(raw, "terminals[]"));
            foreach (var raw in Data.List(spec, "links")) AddLink(Data.Map(raw, "links[]"));
            int operation = 0;
            foreach (var raw in Data.List(spec, "prepare")) Prepare(Data.Map(raw, "prepare[]"), ++operation);

            var scripts = new List<object>();
            if (spec.ContainsKey("script")) scripts.Add(ApplyScript(Data.MapAt(spec, "script"), "$root"));
            foreach (var raw in Data.List(spec, "scripts")) scripts.Add(ApplyScript(Data.Map(raw, "scripts[]"), null));

            var manager = new CogJobManager(jobName);
            try
            {
                var input = new CogAcqFifoSynthetic(images[0].Path);
                string format = Data.Text(acquisition, "pixelFormat");
                if (format != null) input.OutputPixelFormat = (CogImagePixelFormatConstants)Enum.Parse(typeof(CogImagePixelFormatConstants), format);
                var job = new CogJob(jobName)
                {
                    VisionTool = root,
                    RunMode = CogJobRunModeConstants.AcquisitionAndImageProcessing,
                    AcqFifo = input
                };
                manager.JobAdd(job);
                job.VisionToolLinkAdd(new CogVTLink(CogLinkTypeConstants.InputImage, source.Name, null, source, job, null,
                    "InputImage", CogDestinationQueueConstants.NotApplicable));
                string pending = Path.Combine(output, "project.pending.vpp");
                string final = Path.Combine(output, "project.vpp");
                CogSerializer.SaveObjectToFile(manager, pending);
                foreach (var row in resources.Cast<Dictionary<string, object>>())
                    Data.CheckHash(Data.Text(row, "path"), Data.Text(row, "sha256"));
                foreach (var row in scripts.Cast<Dictionary<string, object>>())
                    Data.CheckHash(Data.Text(row, "path"), Data.Text(row, "sha256"));
                Data.CheckHash(images[0].Path, images[0].Hash);
                Data.Write(Path.Combine(output, "images.json"), Data.Object("schemaVersion", 1,
                    "images", images.Select(i => Data.Object("path", i.Path, "sha256", i.Hash)).ToArray()));
                var result = Data.Object("project", final, "projectSha256", Data.Hash(pending),
                    "specification", specification, "specSha256", Data.Hash(specification), "sdk", Sdk.VersionInfo(),
                    "job", jobName, "root", root.Name, "imageSource", source.Name, "savedImage", images[0].Path,
                    "imageCount", images.Length, "templates", catalog, "assets", resources, "scripts", scripts, "prepare", actionLog);
                Data.Write(Path.Combine(output, "build.json"), result);
                File.Move(pending, final);
                return result;
            }
            finally { manager.Shutdown(); }
        }

        private static string Name(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\', '\n', '\r' }) >= 0)
                throw new CliException("ENGINEERING_NAME", "Expected a nonblank item name without path separators: " + name);
            return name;
        }

        private ICogTool Node(string id)
        {
            ICogTool tool;
            if (!nodes.TryGetValue(id, out tool)) throw new CliException("NODE_MISSING", id);
            return tool;
        }

        private void AddNode(Dictionary<string, object> row)
        {
            string id = Data.RequireText(row, "id");
            if (!Regex.IsMatch(id, @"^[A-Za-z][A-Za-z0-9_-]*$") || nodes.ContainsKey(id))
                throw new CliException("NODE_ID", "Invalid or repeated node: " + id);
            string name = Name(Data.Text(row, "name", id));
            string parentId = Data.Text(row, "host", "$root");
            var parent = Node(parentId) as CogToolGroup;
            if (parent == null) throw new CliException("NODE_HOST", parentId + " cannot contain " + id);
            if (parent.Tools.Cast<ICogTool>().Any(t => Data.Same(t.Name, name)))
                throw new CliException("DUPLICATE_TOOL_NAME", parentId + "/" + name);
            var entry = TemplateEntry.Select(templates, Data.RequireText(row, "template"));
            try
            {
                string form;
                var tool = entry.Create(out form);
                tool.Name = name;
                foreach (var value in Data.MapAt(row, "set")) Members.Set(tool, value.Key, value.Value);
                if (Data.Flag(row, "disableLastRunGraphics"))
                {
                    var record = tool.GetType().GetProperty("LastRunRecordEnable");
                    if (record != null && record.GetSetMethod() != null && record.PropertyType.IsEnum)
                        record.SetValue(tool, Enum.ToObject(record.PropertyType, 0), null);
                }
                parent.Tools.Add(tool);
                nodes.Add(id, tool);
                catalog.Add(Data.Object("node", id, "name", name, "host", parentId, "id", entry.Id, "form", form,
                    "templateSha256", Data.Hash(entry.File), "type", tool.GetType().FullName, "parameters", Data.MapAt(row, "set")));
            }
            catch (Exception e)
            {
                var cli = e as CliException;
                throw new CliException(cli == null ? "NODE_CREATE" : cli.Code, "nodes." + id + ": " + e.GetBaseException().Message,
                    cli == null ? 3 : cli.Exit);
            }
        }

        private void AddTerminal(Dictionary<string, object> row)
        {
            string host = Data.Text(row, "host", "$root");
            var block = Node(host) as CogToolBlock;
            if (block == null) throw new CliException("TERMINAL_HOST", host);
            string type = Data.RequireText(row, "type");
            string name = Name(Data.RequireText(row, "name"));
            string direction = Data.RequireText(row, "direction");
            if (direction != "input" && direction != "output") throw new CliException("TERMINAL_DIRECTION", direction);
            var ports = direction == "input" ? block.Inputs : block.Outputs;
            if (ports.Cast<CogToolBlockTerminal>().Any(p => Data.Same(p.Name, name))) throw new CliException("TERMINAL_DUPLICATE", host + "/" + name);
            Type native = Sdk.Resolve(type);
            var terminal = new CogToolBlockTerminal(name, native);
            if (row.ContainsKey("value")) terminal.Value = Members.ConvertValue(row["value"], native);
            ports.Add(terminal);
        }

        private Tuple<ICogTool, string, Type> Endpoint(Dictionary<string, object> row, bool write)
        {
            string id = Data.RequireText(row, "node");
            var tool = Node(id);
            if (!row.ContainsKey("terminal"))
            {
                string member = Data.RequireText(row, "member");
                return Tuple.Create(tool, member, DescribeMember(tool, member, write));
            }
            var block = tool as CogToolBlock;
            string side = Data.RequireText(row, "direction");
            if (block == null || (side != "input" && side != "output")) throw new CliException("LINK_TERMINAL_HOST", id);
            string name = Data.RequireText(row, "terminal");
            var collection = side == "input" ? block.Inputs : block.Outputs;
            var port = collection.Cast<CogToolBlockTerminal>().SingleOrDefault(p => p.Name == name);
            if (port == null) throw new CliException("LINK_TERMINAL", id + "/" + name);
            return Tuple.Create((ICogTool)collection, "Item[\"" + port.ID + "\"].Value", port.ValueType);
        }

        private void AddLink(Dictionary<string, object> row)
        {
            var from = Endpoint(Data.MapAt(row, "from"), false);
            var to = Endpoint(Data.MapAt(row, "to"), true);
            try
            {
                var bindings = Members.Get(to.Item1, "DataBindings") as CogDataBindingsCollection;
                if (bindings == null || bindings.Cast<CogDataBinding>().Any(b => b.DestinationPath == to.Item2))
                    throw new CliException("LINK_DESTINATION", to.Item1.Name + "." + to.Item2);
                Type sourceType = from.Item3;
                Type destType = to.Item3;
                if (sourceType != null && destType != null && !destType.IsAssignableFrom(sourceType)
                    && !(Members.IsNumeric(sourceType) && Members.IsNumeric(destType)))
                    throw new CliException("LINK_TYPES", sourceType.FullName + " -> " + destType.FullName);
                var link = bindings.Add(to.Item2, from.Item1, from.Item2);
                if (link.DestinationProperty == null)
                    throw new CliException("LINK_DESTINATION", "The SDK could not resolve the target property.");
            }
            catch (Exception e)
            {
                var cli = e as CliException;
                throw new CliException(cli == null ? "LINK_INVALID" : cli.Code,
                    from.Item1.Name + "." + from.Item2 + " -> " + to.Item1.Name + "." + to.Item2 + ": " + e.GetBaseException().Message);
            }
        }

        private static Type DescribeMember(ICogTool tool, string path, bool write)
        {
            Type type = tool.GetType();
            string[] parts = path.Split('.');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Contains("[")) return null; // SDK validates indexed paths.
                bool leaf = i == parts.Length - 1;
                if (leaf && !write && part.EndsWith("()", StringComparison.Ordinal))
                {
                    var method = type.GetMethod(part.Substring(0, part.Length - 2), Type.EmptyTypes);
                    if (method == null) throw new CliException("LINK_MEMBER", path);
                    return method.ReturnType;
                }
                var property = type.GetProperty(part);
                if (property == null || (write && leaf ? property.GetSetMethod() == null : property.GetGetMethod() == null))
                    throw new CliException("LINK_MEMBER", path);
                type = property.PropertyType;
            }
            return type;
        }

        private void Prepare(Dictionary<string, object> row, int number)
        {
            string id = Data.RequireText(row, "node");
            var tool = Node(id);
            string action = Data.RequireText(row, "action");
            string path = Data.Text(row, "member", "");
            try
            {
                switch (action)
                {
                    case "set":
                        Members.Set(tool, path, Data.Get(row, "value"));
                        break;
                    case "load-image":
                    case "load-object":
                        string asset = Data.RequireText(row, "asset"), file;
                        if (!assets.TryGetValue(asset, out file)) throw new CliException("ASSET_MISSING", asset);
                        object prepared = action == "load-image" ? Sdk.LoadImage(file) : CogSerializer.LoadObjectFromFile(file);
                        Members.Set(tool, path, prepared, true);
                        break;
                    case "call":
                        Members.Call(Members.Get(tool, path), Data.RequireText(row, "method"), Data.List(row, "args"));
                        break;
                    case "assert":
                        object actual = Members.Get(tool, path);
                        if (actual != null && actual.GetType().IsEnum) actual = actual.ToString();
                        if (!Object.Equals(actual, Data.Get(row, "equals")))
                            throw new CliException("PREPARE_ASSERT", "Actual " + Data.Json(actual) + ", expected " + Data.Json(Data.Get(row, "equals")));
                        break;
                    default: throw new CliException("PREPARE_ACTION", action);
                }
                actionLog.Add(Data.Object("number", number, "node", id, "action", action, "member", path, "status", "ok"));
            }
            catch (Exception e)
            {
                var cli = e as CliException;
                throw new CliException(cli == null ? "PREPARE_FAILED" : cli.Code,
                    "prepare[" + (number - 1) + "] " + id + "." + path + ": " + e.GetBaseException().Message, cli == null ? 3 : cli.Exit);
            }
        }

        private object ApplyScript(Dictionary<string, object> row, string defaultHost)
        {
            string id = Data.Text(row, "host", defaultHost);
            if (id == null) throw new CliException("SCRIPT_HOST", "Choose host for each scripts[] entry.");
            var block = Node(id) as CogToolBlock;
            if (block == null || block.Script != null) throw new CliException("SCRIPT_HOST", "Expected a ToolBlock with no script: " + id);
            string path = Data.Asset(directory, Data.RequireText(row, "path"));
            string hash = Data.Hash(path);
            Data.CheckHash(path, Data.Text(row, "sha256"));
            var style = (CogToolBlockScriptTypeConstants)Enum.Parse(typeof(CogToolBlockScriptTypeConstants), Data.Text(row, "kind", "Advanced"));
            block.CreateNewScript(CogScriptLanguageConstants.ScriptCSharp, style);
            var script = new CogScriptSupport(block.Script);
            var refs = new ArrayList(script.References);
            var automatic = nodes.Values.Select(t => t.GetType().Assembly.GetName().Name + ".dll");
            var requested = Data.List(row, "references").Select(v => (string)v);
            foreach (string dll in automatic.Concat(requested).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (String.IsNullOrWhiteSpace(dll) || dll != Path.GetFileName(dll) || !dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    throw new CliException("SCRIPT_REFERENCE", dll);
                if (refs.Cast<CogReferencedAssembly>().Any(r => Data.Same(r.Name, dll))) continue;
                bool installed = File.Exists(Path.Combine(Sdk.References, dll)) || File.Exists(Path.Combine(Sdk.Binary, dll));
                if (!installed && !File.Exists(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), dll)))
                    throw new CliException("SCRIPT_REFERENCE", dll);
                refs.Add(new CogReferencedAssembly(dll, "", installed ? CogReferencedAssemblyPathConstants.VisionPro : CogReferencedAssemblyPathConstants.System));
            }
            script.References = refs;
            script.Source = File.ReadAllText(path, Data.Utf8);
            bool compiled = script.TempCompile();
            var messages = script.Results == null ? new string[0] : script.Results.Cast<object>().Select(r => r.ToString()).ToArray();
            Data.Write(Path.Combine(output, "compiler-" + (id == "$root" ? "root" : id) + ".json"), Data.Object("ok", compiled, "messages", messages, "sourceSha256", hash));
            if (!compiled) throw new CliException("SCRIPT_COMPILE", id + ": " + String.Join(Environment.NewLine, messages), 3);
            block.Script = script;
            if (NativeInspection.ScriptReady(block) == false)
                throw new CliException("SCRIPT_INITIALIZE", block.ScriptError ?? id, 3);
            return Data.Object("host", id, "path", path, "sha256", hash, "references", refs.Cast<CogReferencedAssembly>().Select(r => r.Name).ToArray());
        }
    }
}
