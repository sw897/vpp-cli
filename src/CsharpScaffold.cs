using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Vpp
{
    internal static class CsharpScaffold
    {
        private const string JobManagerType = "Cognex.VisionPro.QuickBuild.CogJobManager";
        private const string AcquisitionType = "Cognex.VisionPro.QuickBuild.Implementation.Internal.CogAcqFifoSynthetic";
        private static readonly Type[] Scalars = { typeof(bool), typeof(string), typeof(int), typeof(long), typeof(float), typeof(double) };
        private static readonly string[] Assets =
        {
            "Common.cs", "OfflineJob.cs", "VppSdk.cs", "VppCaller.cs", "Program.cs", "build.ps1", "VppSample.exe.config"
        };

        internal static Dictionary<string, object> Generate(Arguments request)
        {
            string contractPath = Data.Existing(request.Required("contract"));
            string inspectionPath = Data.Existing(Path.Combine(request.Input, "inspection.json"));
            string nativePath = Data.Existing(Path.Combine(request.Input, "sdk-inspection.json"));
            string contractHash = Data.Hash(contractPath);
            var contract = Data.Read(contractPath);
            Data.Version(contract, "scaffold contract");
            CheckFields(contract, "contract", "schemaVersion", "inputSha256", "inputs", "outputs");
            var inspection = Data.Read(inspectionPath);
            Data.Version(inspection, "inspection");
            var native = Data.Read(nativePath);
            string hash = Data.RequireText(contract, "inputSha256");
            if (!Regex.IsMatch(hash, @"\A[a-fA-F0-9]{64}\z") || !Data.Same(hash, Data.Text(native, "inputSha256"))
                || !Data.Same(hash, Data.Text(inspection, "inputSha256")))
                throw new CliException("SCAFFOLD_PROJECT_MISMATCH", "Contract, saved-state inspection and SDK readback must identify the same VPP.");
            if (Data.Text(native, "mode") != "sdk-readback" || Data.Text(native, "rootType") != JobManagerType)
                throw new CliException("SCAFFOLD_ROOT", "Expected SDK readback of a QuickBuild JobManager. Use inspect --sdk.");
            var jobs = Rows(native, "jobs").ToArray();
            if (jobs.Length != 1)
                throw new CliException("SCAFFOLD_JOB_COUNT", "This scaffold supports exactly one job.");
            if (Data.Text(jobs[0], "acquisition") != AcquisitionType || Data.Text(jobs[0], "runMode") != "AcquisitionAndImageProcessing")
                throw new CliException("SCAFFOLD_ACQUISITION", "Expected a file acquisition job that also executes image processing.");
            if (Equals(Data.Get(inspection, "externalIoEnabled"), true))
                throw new CliException("EXTERNAL_IO_ENABLED", "Use an offline project copy with external I/O disabled.");

            string jobPath = Data.RequireText(jobs[0], "path");
            var tools = Rows(native, "tools").Where(t => Data.RequireText(t, "path").StartsWith(jobPath + "/", StringComparison.Ordinal))
                .ToLookup(t => Data.RequireText(t, "path"), StringComparer.Ordinal);
            var bindings = Rows(native, "bindings").ToLookup(b => Data.Text(b, "destination"), StringComparer.Ordinal);
            string[] inputs = ReadPorts(contract, "inputs", tools, bindings);
            string[] outputs = ReadPorts(contract, "outputs", tools, bindings);
            if (outputs.Length == 0)
                throw new CliException("SCAFFOLD_NO_OUTPUTS", "Select at least one output terminal.");
            Data.CheckHash(contractPath, contractHash);

            foreach (string asset in Assets)
            {
                using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("Vpp.Scaffold." + asset))
                {
                    if (source == null) throw new CliException("SCAFFOLD_RESOURCE", "Build vpp with build.ps1. Missing resource: " + asset, 3);
                    using (var file = File.Create(Path.Combine(request.Out, asset))) source.CopyTo(file);
                }
            }
            File.WriteAllText(Path.Combine(request.Out, "InspectionContract.cs"),
                RenderContract(hash.ToLowerInvariant(), inputs, outputs), Data.Utf8);
            string copy = Path.Combine(request.Out, "contract.json");
            File.Copy(contractPath, copy);
            Data.CheckHash(copy, contractHash);
            return Data.Object("mode", "csharp-scaffold", "inputSha256", hash.ToLowerInvariant(), "contractSha256", contractHash,
                "job", Data.RequireText(jobs[0], "name"), "inputCount", inputs.Length, "outputCount", outputs.Length,
                "source", Path.Combine(request.Out, "VppCaller.cs"), "build", Path.Combine(request.Out, "build.ps1"),
                "contract", copy);
        }

        private static IEnumerable<Dictionary<string, object>> Rows(Dictionary<string, object> parent, string name)
        {
            return Data.List(parent, name).Select(row => Data.Map(row, name + "[]"));
        }

        private static void CheckFields(Dictionary<string, object> row, string context, params string[] allowed)
        {
            string unknown = row.Keys.FirstOrDefault(key => !allowed.Contains(key));
            if (unknown != null) throw new CliException("SCAFFOLD_FIELD", "Unknown field " + unknown + " in " + context + ".");
        }

        private static string[] ReadPorts(Dictionary<string, object> contract, string side,
            ILookup<string, Dictionary<string, object>> tools, ILookup<string, Dictionary<string, object>> bindings)
        {
            bool output = side == "outputs";
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var endpoints = new HashSet<Tuple<string, string>>();
            var definitions = new List<string>();
            foreach (var row in Rows(contract, side))
            {
                CheckFields(row, side, output
                    ? new[] { "key", "host", "terminal", "type", "unit", "allowMissing", "validWhen" }
                    : new[] { "key", "host", "terminal", "type", "unit" });
                string key = Data.RequireText(row, "key");
                string host = Data.RequireText(row, "host");
                string terminal = Data.RequireText(row, "terminal");
                string type = Data.RequireText(row, "type");
                Data.Text(row, "unit");
                if (!keys.Add(key) || !endpoints.Add(Tuple.Create(host, terminal)))
                    throw new CliException("SCAFFOLD_DUPLICATE", "Repeated key or terminal in " + side + ": " + key);
                if (!Scalars.Any(scalar => scalar.FullName == type))
                    throw new CliException("SCAFFOLD_TYPE", "Unsupported scalar type for " + key + ": " + type);
                var hosts = tools[host].ToArray();
                if (hosts.Length != 1)
                    throw new CliException("SCAFFOLD_HOST", "Expected a unique ToolBlock path: " + host);
                var port = RequirePort(hosts[0], side, terminal, type);
                if (!output && IsBoundInput(bindings, host, Data.RequireText(port, "id")))
                    throw new CliException("SCAFFOLD_BOUND_INPUT", "Select an input without an incoming binding: " + host + "/" + terminal);
                if (output && !(Data.Get(row, "allowMissing") is bool))
                    throw new CliException("SCAFFOLD_FIELD", "Specify allowMissing as a boolean for " + key + ".");
                bool allowMissing = Data.Flag(row, "allowMissing");
                string validWhen = Data.Text(row, "validWhen");
                if (validWhen != null)
                {
                    if (!allowMissing || validWhen == terminal)
                        throw new CliException("SCAFFOLD_VALIDITY", "A validity terminal requires allowMissing and a distinct Boolean output: " + key);
                    RequirePort(hosts[0], side, validWhen, typeof(bool).FullName);
                }
                definitions.Add("            new TerminalSpec(" + Literal(key) + ", " + Literal(host) + ", " + Literal(terminal)
                    + ", typeof(" + type + "), " + (allowMissing ? "true" : "false") + ", " + Literal(validWhen) + "),");
            }
            return definitions.ToArray();
        }

        private static Dictionary<string, object> RequirePort(Dictionary<string, object> host, string side, string terminal, string type)
        {
            var ports = Rows(host, side).Where(port => Data.Text(port, "name") == terminal).ToArray();
            string location = Data.Text(host, "path") + "/" + side + "/" + terminal;
            if (ports.Length != 1) throw new CliException("SCAFFOLD_TERMINAL", "Expected a unique terminal: " + location);
            if (Data.Text(ports[0], "valueType") != type)
                throw new CliException("SCAFFOLD_PORT_TYPE", location + " has type " + Data.Text(ports[0], "valueType") + ", expected " + type + ".");
            return ports[0];
        }

        private static bool IsBoundInput(ILookup<string, Dictionary<string, object>> bindings, string host, string portId)
        {
            string member = "Item[\"" + portId + "\"].Value";
            return bindings[host + "/Inputs"].Any(binding =>
            {
                string destination = Data.Text(binding, "destinationMember", "");
                return destination == member || destination.StartsWith(member + ".", StringComparison.Ordinal);
            });
        }

        private static string Literal(string value)
        {
            if (value == null) return "null";
            if (value.Any(Char.IsControl)) throw new CliException("SCAFFOLD_FIELD", "Contract names and paths must use printable characters.");
            return "@\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static string RenderContract(string hash, string[] inputs, string[] outputs)
        {
            return "// Generated from the reviewed terminal contract.\nnamespace Vpp\n{\n    internal static class InspectionContract\n    {\n"
                + "        internal const string InputSha256 = " + Literal(hash) + ";\n"
                + "        internal static readonly TerminalSpec[] Inputs = {\n" + String.Join("\n", inputs) + "\n        };\n"
                + "        internal static readonly TerminalSpec[] Outputs = {\n" + String.Join("\n", outputs) + "\n        };\n    }\n}\n";
        }
    }
}
