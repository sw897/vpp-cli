using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.QuickBuild.Implementation.Internal;
using Cognex.VisionPro.ToolGroup;

namespace Vpp
{
    internal sealed class ToolNode
    {
        internal string Path;
        internal string Parent;
        internal ICogTool Tool;

        private static void Walk(ICogTool tool, string path, string parent, List<ToolNode> ordered)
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

    internal sealed class OfflineFrame
    {
        internal long Iterations;
        internal int Stopped;
        internal long ElapsedMilliseconds;
        internal ICogImage Acquired;

        internal void Validate(int sequence)
        {
            if (Iterations != 1 || Stopped != 1)
                throw new CliException("FRAME_ITERATION", "Expected one job iteration and stop event at frame " + sequence + ".", 3);
            if (Acquired == null)
                throw new CliException("FRAME_IMAGE_MISSING", "No acquired image at frame " + sequence + ".", 3);
        }
    }

    internal sealed class OfflineJob : IDisposable
    {
        private readonly CogJobManager manager;
        private readonly CogAcqFifoSynthetic fifo;
        private readonly CogInputImageTool imageSource;
        private readonly ManualResetEvent completed = new ManualResetEvent(false);
        private int stopped;
        private bool needsStop;
        private bool disposed;

        internal readonly CogJob Job;
        internal readonly List<ToolNode> Tree;

        private OfflineJob(CogJobManager manager, CogJob job, CogAcqFifoSynthetic fifo,
            CogInputImageTool imageSource, List<ToolNode> tree)
        {
            this.manager = manager;
            this.fifo = fifo;
            this.imageSource = imageSource;
            Job = job;
            Tree = tree;
            manager.Stopped += OnStopped;
        }

        internal static OfflineJob Open(string path)
        {
            var manager = CogSerializer.LoadObjectFromFile(path) as CogJobManager;
            if (manager == null) throw new CliException("RUN_ROOT", "Expected a QuickBuild JobManager.");
            try
            {
                if (manager.JobCount != 1) throw new CliException("RUN_JOB_COUNT", "This version runs one-job projects.");
                var job = manager.Job(0);
                var fifo = job.AcqFifo as CogAcqFifoSynthetic;
                if (fifo == null) throw new CliException("RUN_ACQUISITION", "Expected a saved file acquisition job.");
                if (Equals(OptionalProperty(manager, "IOEnable"), true) || Equals(OptionalProperty(manager, "EnableIO"), true))
                    throw new CliException("EXTERNAL_IO_ENABLED", "Use an offline project copy with external I/O disabled.", 3);
                var tree = ToolNode.Walk(job.VisionTool, "Job[0]:" + job.Name);
                var imageSource = FindImageSource(job, tree);
                foreach (var entry in tree)
                {
                    var host = entry.Tool as CogUserTool;
                    if (host != null && ScriptReady(host) == false)
                        throw new CliException("RUN_SCRIPT_ERROR", entry.Path + ": " + host.ScriptError, 3);
                }
                if (job.JobScript != null && job.ScriptObj == null)
                    throw new CliException("RUN_SCRIPT_ERROR", job.ScriptError ?? job.Name, 3);
                return new OfflineJob(manager, job, fifo, imageSource, tree);
            }
            catch
            {
                manager.Shutdown();
                throw;
            }
        }

        internal static bool? ScriptReady(CogUserTool tool)
        {
            if (tool.Script == null) return null;
            var instance = typeof(CogUserTool).GetField("mScriptObj", BindingFlags.Instance | BindingFlags.NonPublic);
            return instance == null ? (bool?)null : instance.GetValue(tool) != null;
        }

        private static object OptionalProperty(object owner, string name)
        {
            if (owner == null) return null;
            var property = owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            return property == null ? null : property.GetValue(owner, null);
        }

        private static CogInputImageTool FindImageSource(CogJob job, List<ToolNode> tree)
        {
            for (int i = 0; i < job.VisionToolLinkCount; i++)
            {
                var link = job.VisionToolLink(i);
                var node = OptionalProperty(link, "DestinationTool") as CogInputImageTool;
                if (node != null && Data.Same(OptionalProperty(link, "DestinationPath") as string, "InputImage")) return node;
            }
            var sources = tree.Select(n => n.Tool).OfType<CogInputImageTool>().ToArray();
            if (sources.Length == 1) return sources[0];
            throw new CliException("RUN_IMAGE_SOURCE", "Cannot identify the unique acquisition image source.", 3);
        }

        private void OnStopped(object sender, EventArgs args)
        {
            Interlocked.Increment(ref stopped);
            completed.Set();
        }

        internal OfflineFrame Run(string image, int sequence, int timeoutSeconds, Action beforeRun)
        {
            if (disposed) throw new ObjectDisposedException("OfflineJob");
            if (needsStop) throw new InvalidOperationException("Reopen the job after an interrupted run.");
            manager.UserQueueFlush();
            manager.FailureQueueFlush();
            fifo.Filename = Path.GetDirectoryName(image);
            fifo.Files = new[] { new FileInfo(image) };
            fifo.FilesIndex = 0;
            imageSource.InputImage = null;
            long previousIterations = Job.TotalJobIterations;
            int previousStopped = Volatile.Read(ref stopped);
            completed.Reset();
            beforeRun();
            var timer = Stopwatch.StartNew();
            needsStop = true;
            manager.Run();
            while (!completed.WaitOne(10))
            {
                Application.DoEvents();
                if (timer.Elapsed.TotalSeconds >= timeoutSeconds)
                    throw new CliException("FRAME_TIMEOUT", "Frame " + sequence + " did not finish in " + timeoutSeconds + " seconds.", 3);
            }
            Application.DoEvents();
            timer.Stop();
            needsStop = false;
            return new OfflineFrame
            {
                Iterations = Job.TotalJobIterations - previousIterations,
                Stopped = Volatile.Read(ref stopped) - previousStopped,
                Acquired = imageSource.InputImage,
                ElapsedMilliseconds = timer.ElapsedMilliseconds
            };
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            manager.Stopped -= OnStopped;
            try
            {
                if (needsStop) manager.Stop();
            }
            finally
            {
                try { manager.Shutdown(); }
                finally { completed.Dispose(); }
            }
        }
    }
}
