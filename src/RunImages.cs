using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.QuickBuild.Implementation.Internal;
using Cognex.VisionPro.ToolBlock;

namespace Vpp
{
    internal static class RunImages
    {
        internal static Dictionary<string, object> Execute(Arguments request)
        {
            string input = Data.Existing(request.Input);
            string hash = Data.Hash(input);
            string manifest = Data.Existing(request.Required("images"));
            string manifestHash = Data.Hash(manifest);
            var inputs = ImageInput.Read(manifest);
            var selections = Selectors(request);
            string output = request.Out;
            string[] csv = CsvColumns(request.Get("csv-outputs"));
            var initial = StaticInspection.Read(input, Path.Combine(output, "preflight"));
            if (Equals(Data.Get(initial, "externalIoEnabled"), true))
                throw new CliException("EXTERNAL_IO_ENABLED", "Use an offline project copy with external I/O disabled.", 3);
            var manager = CogSerializer.LoadObjectFromFile(input) as CogJobManager;
            if (manager == null) throw new CliException("RUN_ROOT", "Expected a QuickBuild JobManager.");
            try
            {
                if (manager.JobCount != 1) throw new CliException("RUN_JOB_COUNT", "This version runs one-job projects.");
                var job = manager.Job(0);
                var fifo = job.AcqFifo as CogAcqFifoSynthetic;
                if (fifo == null) throw new CliException("RUN_ACQUISITION", "Expected a saved file acquisition job.");
                if (Equals(Members.TryGet(manager, "IOEnable"), true) || Equals(Members.TryGet(manager, "EnableIO"), true))
                    throw new CliException("EXTERNAL_IO_ENABLED", "Use an offline project copy with external I/O disabled.", 3);
                string path = "Job[0]:" + job.Name;
                var tree = ToolNode.Walk(job.VisionTool, path);
                var sources = tree.Select(n => n.Tool).OfType<CogInputImageTool>().ToArray();
                var imageSource = ImageSource(job, sources);
                var root = job.VisionTool as CogToolBlock;
                if (csv.Length > 0) ValidateCsv(root, csv);
                foreach (var entry in tree)
                {
                    var host = entry.Tool as CogUserTool;
                    if (host != null && NativeInspection.ScriptReady(host) == false)
                        throw new CliException("RUN_SCRIPT_ERROR", entry.Path + ": " + host.ScriptError, 3);
                }
                if (job.JobScript != null && job.ScriptObj == null)
                    throw new CliException("RUN_SCRIPT_ERROR", job.ScriptError ?? job.Name, 3);
                return ReadFrames(request, input, hash, manifest, manifestHash, inputs, manager, job, fifo, imageSource, root, tree, selections, csv);
            }
            finally { manager.Shutdown(); }
        }

        private static CogInputImageTool ImageSource(CogJob job, CogInputImageTool[] sources)
        {
            for (int i = 0; i < job.VisionToolLinkCount; i++)
            {
                var link = job.VisionToolLink(i);
                var node = Members.TryGet(link, "DestinationTool") as CogInputImageTool;
                if (node != null && Data.Same(Convert.ToString(Members.TryGet(link, "DestinationPath")), "InputImage")) return node;
            }
            if (sources.Length == 1) return sources[0];
            throw new CliException("RUN_IMAGE_SOURCE", "Cannot identify the unique acquisition image source.", 3);
        }

        private static Dictionary<string, string[]> Selectors(Arguments request)
        {
            var answer = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (!request.Has("observe")) return answer;
            var payload = Data.Read(Data.Existing(request.Get("observe")));
            Data.Version(payload, "observe");
            foreach (var row in Data.MapAt(payload, "tools"))
            {
                var fields = row.Value as object[];
                if (fields == null || fields.Length > 64 || fields.Any(s => !(s is string)))
                    throw new CliException("OBSERVE_FIELDS", "Expected up to 64 member paths for: " + row.Key);
                answer.Add(row.Key, fields.Cast<string>().ToArray());
            }
            return answer;
        }

        private static string[] CsvColumns(string value)
        {
            if (value == null) return new string[0];
            var columns = value.Split(',').Select(v => v.Trim()).ToArray();
            if (columns.Any(v => v.Length == 0 || Data.Same(v, "sequence") || Data.Same(v, "image") || Data.Same(v, "imageSha256"))
                || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                throw new CliException("CSV_COLUMNS", "Use unique, nonempty root output names.");
            return columns;
        }

        private static void ValidateCsv(CogToolBlock root, string[] fields)
        {
            if (root == null) throw new CliException("CSV_ROOT", "CSV needs a ToolBlock root.");
            foreach (string name in fields)
            {
                var port = root.Outputs.Cast<CogToolBlockTerminal>().SingleOrDefault(p => p.Name == name);
                if (port == null || !(port.ValueType == typeof(string) || port.ValueType == typeof(bool) || Members.IsNumeric(port.ValueType)))
                    throw new CliException("CSV_FIELD", "Expected a named root scalar terminal: " + name);
            }
        }

        private static Dictionary<string, object> ReadFrames(Arguments request, string input, string hash, string manifest,
            string manifestHash, ImageInput[] inputs, CogJobManager manager, CogJob job, CogAcqFifoSynthetic fifo, CogInputImageTool imageSource,
            CogToolBlock root, List<ToolNode> tree, Dictionary<string, string[]> selections, string[] csv)
        {
            var sync = new object();
            var events = new List<Dictionary<string, object>>();
            var frames = new List<Dictionary<string, object>>();
            string file = Path.Combine(request.Out, "run.json");
            string csvFile = Path.Combine(request.Out, "outputs.csv");
            var run = Data.Object("schemaVersion", 1, "input", input, "inputSha256", hash,
                "manifest", manifest, "manifestSha256", manifestHash, "job", job.Name, "sdk", Sdk.VersionInfo(),
                "frames", frames, "complete", false);
            Data.Write(file, run);
            if (csv.Length > 0)
                File.WriteAllText(csvFile, String.Join(",", new[] { "sequence", "image", "imageSha256" }.Concat(csv).Select(Data.Csv)) + Environment.NewLine, Data.Utf8);

            int active = -1;
            int stopped = 0;
            int timeout = request.Seconds("frame-timeout", 30, 600);
            foreach (var node in tree)
            {
                var tool = node;
                tool.Tool.Ran += (sender, args) =>
                {
                    lock (sync)
                    {
                        if (active < 0) return;
                        object snapshot;
                        try { snapshot = Observation.Snapshot(tool, selections); }
                        catch (Exception e) { snapshot = Data.Object("captureError", e.GetBaseException().Message); }
                        events.Add(Data.Object("frame", active, "event", events.Count, "path", tool.Path,
                            "endedUtc", DateTime.UtcNow.ToString("o"), "snapshot", snapshot));
                    }
                };
            }
            using (var signal = new ManualResetEvent(false))
            {
                CogJobManager.CogJobManagerStoppedEventHandler handler = (sender, args) => { Interlocked.Increment(ref stopped); signal.Set(); };
                manager.Stopped += handler;
                try
                {
                    for (int i = 0; i < inputs.Length; ++i)
                    {
                        var image = inputs[i];
                        string folder = "frame-" + i.ToString("D3");
                        string frameDir = Path.Combine(request.Out, folder);
                        Directory.CreateDirectory(frameDir);
                        manager.UserQueueFlush();
                        manager.FailureQueueFlush();
                        fifo.Filename = Path.GetDirectoryName(image.Path);
                        fifo.Files = new[] { new FileInfo(image.Path) };
                        fifo.FilesIndex = 0;
                        imageSource.InputImage = null;
                        long iterations = job.TotalJobIterations;
                        int previousStopped = stopped;
                        signal.Reset();
                        lock (sync) { events.Clear(); active = i; }
                        var timer = Stopwatch.StartNew();
                        manager.Run();
                        while (!signal.WaitOne(10))
                        {
                            Application.DoEvents();
                            if (timer.Elapsed.TotalSeconds >= timeout)
                                throw new CliException("FRAME_TIMEOUT", "Frame " + i + " did not finish in " + timeout + " seconds.", 3);
                        }
                        Application.DoEvents();
                        timer.Stop();
                        Dictionary<string, object>[] observed;
                        lock (sync) { active = -1; observed = events.ToArray(); }
                        Data.Write(Path.Combine(frameDir, "trace.json"), observed);
                        if (job.TotalJobIterations - iterations != 1 || stopped - previousStopped != 1)
                            throw new CliException("FRAME_ITERATION", "Expected one job iteration and stop event at frame " + i + ".", 3);

                        var acquired = imageSource.InputImage;
                        if (acquired == null) throw new CliException("FRAME_IMAGE_MISSING", "No acquired image at frame " + i + ".", 3);
                        string png = Path.Combine(frameDir, "acquired.png");
                        using (var bitmap = acquired.ToBitmap()) bitmap.Save(png, ImageFormat.Png);
                        var records = new List<object>();
                        var graphics = new List<object>();
                        try { Observation.ReadRecord(job.VisionTool.CreateLastRunRecord(), "", records, graphics); }
                        catch (Exception e) { records.Add(Data.Object("captureError", e.GetBaseException().Message)); }
                        Data.Write(Path.Combine(frameDir, "records.json"), records);
                        Data.Write(Path.Combine(frameDir, "graphics.json"), graphics);
                        var counts = observed.GroupBy(e => (string)e["path"]).ToDictionary(g => g.Key, g => g.Count());
                        var end = tree.Select(n => Data.Object("path", n.Path, "executions", counts.ContainsKey(n.Path) ? counts[n.Path] : 0,
                            "snapshot", ReadEnd(n, selections))).ToArray();
                        var outputs = root == null ? Data.Object() : Observation.ReadPorts(root.Outputs);
                        var frame = Data.Object("sequence", i, "image", image.Path, "imageSha256", image.Hash, "acquiredSha256", Data.Hash(png),
                            "acquired", Observation.Describe(acquired), "directory", folder, "elapsedMs", timer.ElapsedMilliseconds,
                            "iterations", job.TotalJobIterations - iterations, "stopped", stopped - previousStopped,
                            "acquisitionStatus", Observation.Status(job.AcquisitionRunStatus), "jobStatus", Observation.Status(job.RunStatus),
                            "rootStatus", Observation.Status(job.VisionTool.RunStatus), "events", observed.Length, "graphics", graphics.Count,
                            "outputs", outputs, "tools", end);
                        Data.Write(Path.Combine(frameDir, "frame.json"), frame);
                        frames.Add(frame);
                        if (csv.Length > 0)
                            File.AppendAllText(csvFile, String.Join(",", new object[] { i, image.Path, image.Hash }.Concat(csv.Select(c => outputs[c])).Select(Data.Csv))
                                + Environment.NewLine, Data.Utf8);
                        Data.Write(file, run);
                        Console.Error.WriteLine("Frame " + (i + 1) + "/" + inputs.Length + " " + Path.GetFileName(image.Path));
                    }
                }
                finally
                {
                    manager.Stopped -= handler;
                    if (active >= 0) manager.Stop();
                }
            }
            foreach (var image in inputs.GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
                Data.CheckHash(image.Path, image.Hash);
            Data.CheckHash(input, hash);
            Data.CheckHash(manifest, manifestHash);
            run["complete"] = true;
            Data.Write(file, run);
            return Data.Object("mode", "offline-job", "inputSha256", hash, "frames", frames.Count, "run", file,
                "csv", csv.Length > 0 ? csvFile : null, "executionErrorFrames", frames.Count(f =>
                {
                    var status = Data.MapAt(f, "rootStatus");
                    return Data.Same(Data.Text(status, "result"), "Error");
                }));
        }

        private static object ReadEnd(ToolNode node, Dictionary<string, string[]> selectors)
        {
            try { return Observation.Snapshot(node, selectors); }
            catch (Exception e) { return Data.Object("captureError", e.GetBaseException().Message); }
        }
    }
}
