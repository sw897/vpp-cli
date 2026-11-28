using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;

namespace Vpp
{
    internal static class NativeInspection
    {
        internal static Dictionary<string, object> Read(Arguments request)
        {
            string file = Data.Existing(request.Input);
            string hash = Data.Hash(file);
            object restored = CogSerializer.LoadObjectFromFile(file);
            var manager = restored as CogJobManager;
            var job = restored as CogJob;
            var tool = restored as ICogTool;
            var jobs = new List<object>();
            var tools = new List<ToolNode>();
            var scripts = new List<object>();
            var number = 0;
            try
            {
                if (manager != null)
                {
                    for (int i = 0; i < manager.JobCount; ++i) ReadJob(manager.Job(i), i, jobs, tools, scripts, request.Out, ref number);
                }
                else if (job != null) ReadJob(job, 0, jobs, tools, scripts, request.Out, ref number);
                else if (tool != null) tools.AddRange(ToolNode.Walk(tool, "$root"));
                var paths = new Dictionary<object, string>();
                foreach (var item in tools)
                {
                    if (!paths.ContainsKey(item.Tool)) paths.Add(item.Tool, item.Path);
                    var block = item.Tool as CogToolBlock;
                    if (block != null) IndexPorts(paths, item.Path, block);
                }
                var rows = new List<object>();
                var bindings = new List<object>();
                foreach (var row in jobs.Cast<Dictionary<string, object>>())
                foreach (var raw in (List<object>)row["links"])
                {
                    var link = Data.Map(raw, "job.links[]");
                    string start = Data.Text(link, "source");
                    string end = Data.Text(link, "destination");
                    string jobPath = Data.Text(row, "path");
                    string suffix = end == null ? null : "/" + end;
                    var node = suffix == null ? null : tools.FirstOrDefault(t => t.Path.StartsWith(jobPath + "/", StringComparison.Ordinal)
                        && t.Path.EndsWith(suffix, StringComparison.Ordinal));
                    bindings.Add(Data.Object("source", start ?? jobPath + "/Acquisition", "sourceMember", Data.Text(link, "sourceMember"),
                        "destination", node == null ? end : node.Path, "destinationMember", Data.Text(link, "destinationMember"), "kind", Data.Text(link, "kind")));
                }
                foreach (var item in tools)
                {
                    var block = item.Tool as CogToolBlock;
                    var user = item.Tool as CogUserTool;
                    var evidence = Data.Object("path", item.Path, "parent", item.Parent, "name", item.Tool.Name, "type", item.Tool.GetType().FullName,
                        "savedValues", Observation.Selected(item.Tool, new[] { "Region", "SearchRegion", "RunParams.NumPoints", "RunParams.AcceptThreshold",
                            "Pattern.Trained", "Pattern.TrainRegion", "Pattern.Origin", "Pattern.TrainAlgorithm", "RunParams.SpaceToOutput" }));
                    if (block != null)
                    {
                        evidence["inputs"] = Observation.PortDefinitions(block.Inputs);
                        evidence["outputs"] = Observation.PortDefinitions(block.Outputs);
                        ReadLinks(paths, block.Inputs, bindings);
                        ReadLinks(paths, block.Outputs, bindings);
                    }
                    if (user != null)
                    {
                        evidence["scriptMessages"] = user.ScriptError;
                        evidence["scriptReady"] = ScriptReady(user);
                        if (user.Script != null) SaveScript(user.Script, item.Path, user.ScriptError, scripts, request.Out, ref number);
                    }
                    ReadLinks(paths, item.Tool, bindings);
                    rows.Add(evidence);
                }
                var result = Data.Object("mode", "sdk-readback", "input", file, "inputSha256", hash,
                    "rootType", restored == null ? null : restored.GetType().FullName, "sdk", Sdk.VersionInfo(), "jobs", jobs,
                    "tools", rows, "bindings", bindings, "scripts", scripts, "ran", false);
                Data.CheckHash(file, hash);
                Data.Write(Path.Combine(request.Out, "sdk-inspection.json"), result);
                return result;
            }
            finally { if (manager != null) manager.Shutdown(); }
        }

        internal static bool? ScriptReady(CogUserTool tool)
        {
            if (tool.Script == null) return null;
            var instance = typeof(CogUserTool).GetField("mScriptObj", BindingFlags.Instance | BindingFlags.NonPublic);
            return instance == null ? (bool?)null : instance.GetValue(tool) != null;
        }

        private static void ReadJob(CogJob job, int index, List<object> jobs, List<ToolNode> tools, List<object> scripts, string output, ref int number)
        {
            string path = "Job[" + index + "]:" + job.Name;
            tools.AddRange(ToolNode.Walk(job.VisionTool, path));
            var links = new List<object>();
            for (int i = 0; i < job.VisionToolLinkCount; i++)
            {
                object link = job.VisionToolLink(i);
                links.Add(Data.Object("name", Members.TryGet(link, "LinkName"), "kind", Convert.ToString(Members.TryGet(link, "Type"), Data.Invariant),
                    "source", (Members.TryGet(link, "SourceTool") as ICogTool) == null ? null : ((ICogTool)Members.TryGet(link, "SourceTool")).Name,
                    "sourceMember", Members.TryGet(link, "SourcePath"), "destination", (Members.TryGet(link, "DestinationTool") as ICogTool) == null ?
                        null : ((ICogTool)Members.TryGet(link, "DestinationTool")).Name, "destinationMember", Members.TryGet(link, "DestinationPath")));
            }
            jobs.Add(Data.Object("name", job.Name, "path", path, "acquisition", job.AcqFifo == null ? null : job.AcqFifo.GetType().FullName,
                "file", Members.TryGet(job.AcqFifo, "Filename"), "runMode", job.RunMode.ToString(), "links", links, "scriptError", job.ScriptError));
            if (job.JobScript != null) SaveScript(job.JobScript, path, job.ScriptError, scripts, output, ref number);
        }

        private static void IndexPorts(Dictionary<object, string> index, string path, CogToolBlock block)
        {
            index[block.Inputs] = path + "/Inputs";
            index[block.Outputs] = path + "/Outputs";
            foreach (CogToolBlockTerminal port in block.Inputs) index[port] = path + "/Inputs/" + port.Name;
            foreach (CogToolBlockTerminal port in block.Outputs) index[port] = path + "/Outputs/" + port.Name;
        }

        private static void ReadLinks(Dictionary<object, string> index, object owner, List<object> result)
        {
            var values = Members.TryGet(owner, "DataBindings") as CogDataBindingsCollection;
            if (values == null) return;
            foreach (CogDataBinding binding in values)
            {
                try
                {
                    string source, destination;
                    if (binding.Source == null || !index.TryGetValue(binding.Source, out source))
                        source = binding.Source == null ? null : binding.Source.GetType().FullName;
                    if (binding.Destination == null || !index.TryGetValue(binding.Destination, out destination))
                        destination = index[owner];
                    result.Add(Data.Object("source", source, "sourceMember", binding.SourcePath, "destination", destination,
                        "destinationMember", binding.DestinationPath, "updateError", binding.UpdateException == null ? null : binding.UpdateException.Message));
                }
                catch (Exception e) { result.Add(Data.Object("owner", index[owner], "unavailable", e.GetBaseException().Message)); }
            }
        }

        private static void SaveScript(CogScriptSupport script, string host, string error, List<object> list, string output, ref int number)
        {
            string content = script.Source;
            if (String.IsNullOrWhiteSpace(content)) return;
            string leaf = "sdk-script-" + (++number).ToString("D3") + ".txt";
            string path = Path.Combine(output, leaf);
            File.WriteAllText(path, content, Data.Utf8);
            list.Add(Data.Object("host", host, "file", leaf, "sha256", Data.Hash(path), "language", script.Language.ToString(), "scriptError", error));
        }
    }
}
