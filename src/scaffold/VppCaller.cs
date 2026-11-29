using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;

namespace Vpp
{
    internal sealed class TerminalSpec
    {
        internal readonly string Key;
        internal readonly string Host;
        internal readonly string Terminal;
        internal readonly Type Type;
        internal readonly bool AllowMissing;
        internal readonly string ValidWhen;

        internal TerminalSpec(string key, string host, string terminal, Type type, bool allowMissing, string validWhen)
        {
            Key = key;
            Host = host;
            Terminal = terminal;
            Type = type;
            AllowMissing = allowMissing;
            ValidWhen = validWhen;
        }
    }

    public sealed class VppFrame
    {
        public int Sequence { get; internal set; }
        public string Image { get; internal set; }
        public string ImageSha256 { get; internal set; }
        public string AcquiredSha256 { get; internal set; }
        public long Iterations { get; internal set; }
        public int Stopped { get; internal set; }
        public string AcquisitionStatus { get; internal set; }
        public string JobStatus { get; internal set; }
        public string RootStatus { get; internal set; }
        public bool ExecutionError { get; internal set; }
        public IDictionary<string, object> Outputs { get; private set; }
        public IDictionary<string, object> Sources { get; private set; }

        internal VppFrame()
        {
            Outputs = Data.Object();
            Sources = Data.Object();
        }
    }

    public sealed class VppCaller : IDisposable
    {
        private readonly int thread = Thread.CurrentThread.ManagedThreadId;
        private readonly object captureLock = new object();
        private readonly OfflineJob session;
        private readonly BoundTerminal[] inputs;
        private readonly OutputSource[] sources;
        private int sequence;
        private bool running;
        private bool capturing;
        private bool disposed;

        public string VppSha256 { get { return InspectionContract.InputSha256; } }
        public string JobName { get { return session.Job.Name; } }

        // Initialize the installed SDK with VppSdk.Initialize on this STA thread before opening a project.
        public VppCaller(string vppFile)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException("Open and run the VPP on a single STA thread.");
            vppFile = Data.Existing(vppFile);
            Data.CheckHash(vppFile, VppSha256);
            session = OfflineJob.Open(vppFile);
            try
            {
                Data.CheckHash(vppFile, VppSha256);
                inputs = InspectionContract.Inputs.Select(spec => Bind(spec, false)).ToArray();
                sources = InspectionContract.Outputs.Select(spec => Bind(spec, true)).GroupBy(port => port.Block)
                    .Select(group => new OutputSource(this, group.Key, group.ToArray())).ToArray();
                foreach (var source in sources) source.Block.Ran += source.Capture;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        // Keep one caller for a sequence. Omitted input overrides use the values saved in the VPP.
        public VppFrame RunImage(string imageFile, IDictionary<string, object> parameters = null, int timeoutSeconds = 30)
        {
            CheckIdle();
            if (disposed) throw new ObjectDisposedException("VppCaller");
            if (timeoutSeconds < 1 || timeoutSeconds > 600) throw new ArgumentOutOfRangeException("timeoutSeconds");
            string image = Data.Existing(imageFile);
            string hash = Data.Hash(image);
            var values = PrepareInputs(parameters);
            OfflineFrame execution;
            running = true;
            try
            {
                foreach (var pair in values)
                    if (!Equals(pair.Key.Port.Value, pair.Value)) pair.Key.Port.Value = pair.Value;
                execution = session.Run(image, sequence, timeoutSeconds, () =>
                {
                    lock (captureLock)
                    {
                        foreach (var source in sources) source.Reset();
                        capturing = true;
                    }
                });
            }
            finally
            {
                lock (captureLock) capturing = false;
                running = false;
            }
            execution.Validate(sequence);
            Data.CheckHash(image, hash);
            var job = session.Job;
            var frame = new VppFrame
            {
                Sequence = sequence++, Image = image, ImageSha256 = hash, AcquiredSha256 = AcquiredHash(execution.Acquired),
                Iterations = execution.Iterations, Stopped = execution.Stopped, AcquisitionStatus = job.AcquisitionRunStatus.Result.ToString(),
                JobStatus = job.RunStatus.Result.ToString(), RootStatus = job.VisionTool.RunStatus.Result.ToString()
            };
            frame.ExecutionError = frame.AcquisitionStatus == "Error" || frame.JobStatus == "Error" || frame.RootStatus == "Error"
                || sources.Any(source => source.HadError);
            foreach (var source in sources) source.Publish(frame);
            return frame;
        }

        private void CheckIdle()
        {
            if (Thread.CurrentThread.ManagedThreadId != thread || running)
                throw new InvalidOperationException("Use the caller sequentially on its owning STA thread.");
        }

        private BoundTerminal Bind(TerminalSpec spec, bool output)
        {
            var candidates = session.Tree.Where(node => node.Path == spec.Host).ToArray();
            var block = candidates.Length == 1 ? candidates[0].Tool as CogToolBlock : null;
            if (block == null) throw new CliException("SCAFFOLD_HOST", "ToolBlock no longer matches the contract: " + spec.Host, 3);
            var ports = output ? block.Outputs : block.Inputs;
            var port = FindPort(ports, spec.Host, spec.Terminal, spec.Type);
            return new BoundTerminal
            {
                Spec = spec, Block = block, Port = port, SavedInput = output ? null : port.Value,
                Validity = spec.ValidWhen == null ? null : FindPort(ports, spec.Host, spec.ValidWhen, typeof(bool))
            };
        }

        private static CogToolBlockTerminal FindPort(CogToolBlockTerminalCollection ports, string host, string name, Type type)
        {
            var candidates = ports.Cast<CogToolBlockTerminal>().Where(port => port.Name == name).ToArray();
            if (candidates.Length != 1 || candidates[0].ValueType != type)
                throw new CliException("SCAFFOLD_PORT_TYPE", "Terminal no longer matches the contract: " + host + "/" + name, 3);
            return candidates[0];
        }

        private Dictionary<BoundTerminal, object> PrepareInputs(IDictionary<string, object> parameters)
        {
            var result = inputs.ToDictionary(port => port, port => port.SavedInput);
            if (parameters == null) return result;
            foreach (var pair in parameters)
            {
                var port = inputs.SingleOrDefault(value => value.Spec.Key == pair.Key);
                if (port == null) throw new CliException("SCAFFOLD_INPUT", "Input is outside the contract: " + pair.Key);
                result[port] = ConvertInput(port.Spec, pair.Value);
            }
            return result;
        }

        private static object ConvertInput(TerminalSpec spec, object value)
        {
            try
            {
                if (value != null && value.GetType() == spec.Type && IsFinite(value)) return value;
                if (value != null && IsNumber(spec.Type) && IsNumber(value.GetType()) && IsFinite(value))
                {
                    if (spec.Type == typeof(int) || spec.Type == typeof(long))
                    {
                        if (value is double || value is float)
                        {
                            double number = Convert.ToDouble(value, Data.Invariant);
                            if (Math.Truncate(number) != number) throw new InvalidCastException();
                        }
                        else
                        {
                            decimal number = Convert.ToDecimal(value, Data.Invariant);
                            if (Decimal.Truncate(number) != number) throw new InvalidCastException();
                        }
                    }
                    var converted = Convert.ChangeType(value, spec.Type, Data.Invariant);
                    if (IsFinite(converted)) return converted;
                }
            }
            catch (InvalidCastException) { }
            catch (OverflowException) { }
            throw new CliException("SCAFFOLD_INPUT_TYPE", "Expected a value of type " + spec.Type.FullName + " for " + spec.Key + ".");
        }

        private static bool IsNumber(Type type)
        {
            var code = Type.GetTypeCode(type);
            return !type.IsEnum && code >= TypeCode.SByte && code <= TypeCode.Decimal;
        }

        private static bool IsFinite(object value)
        {
            if (value is double) return !Double.IsNaN((double)value) && !Double.IsInfinity((double)value);
            if (value is float) return !Single.IsNaN((float)value) && !Single.IsInfinity((float)value);
            return true;
        }

        private static string AcquiredHash(ICogImage acquired)
        {
            using (var bitmap = acquired.ToBitmap())
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                stream.Position = 0;
                return Data.Hash(stream);
            }
        }

        public void Dispose()
        {
            CheckIdle();
            if (disposed) return;
            disposed = true;
            foreach (var source in sources) source.Block.Ran -= source.Capture;
            session.Dispose();
        }

        private sealed class BoundTerminal
        {
            internal TerminalSpec Spec;
            internal CogToolBlock Block;
            internal CogToolBlockTerminal Port;
            internal CogToolBlockTerminal Validity;
            internal object SavedInput;
        }

        private sealed class OutputSource
        {
            private readonly VppCaller caller;
            private readonly BoundTerminal[] terminals;
            private readonly Dictionary<BoundTerminal, object> values = new Dictionary<BoundTerminal, object>();
            private int executions;
            private string status;
            private Exception captureError;
            internal readonly CogToolBlock Block;
            internal bool HadError { get; private set; }

            internal OutputSource(VppCaller caller, CogToolBlock block, BoundTerminal[] terminals)
            {
                this.caller = caller;
                this.terminals = terminals;
                Block = block;
            }

            internal void Reset()
            {
                values.Clear();
                executions = 0;
                status = null;
                captureError = null;
                HadError = false;
            }

            internal void Capture(object sender, EventArgs args)
            {
                lock (caller.captureLock)
                {
                    if (!caller.capturing) return;
                    executions++;
                    values.Clear();
                    try
                    {
                        status = Block.RunStatus.Result.ToString();
                        if (status == "Error") { HadError = true; return; }
                        foreach (var terminal in terminals)
                        {
                            if (terminal.Validity != null && !Equals(terminal.Validity.Value, true)) continue;
                            var value = terminal.Port.Value;
                            if (value != null && (value.GetType() != terminal.Spec.Type || !IsFinite(value)))
                                throw new InvalidOperationException("Invalid value for " + terminal.Spec.Host + "/" + terminal.Spec.Terminal + ".");
                            values.Add(terminal, value);
                        }
                    }
                    catch (Exception error) { captureError = error; }
                }
            }

            internal void Publish(VppFrame frame)
            {
                if (captureError != null)
                    throw new CliException("SCAFFOLD_CAPTURE", captureError.GetBaseException().Message, 3);
                foreach (var terminal in terminals)
                {
                    object value = null;
                    string state;
                    if (frame.ExecutionError) state = "execution-error";
                    else if (executions == 0) state = "not-run";
                    else if (!values.TryGetValue(terminal, out value)) state = "invalid";
                    else state = value == null ? "null" : "current";
                    var spec = terminal.Spec;
                    if (!frame.ExecutionError && value == null && !spec.AllowMissing)
                        throw new CliException("SCAFFOLD_OUTPUT_MISSING", "Required output " + spec.Key + " is " + state
                            + " at frame " + frame.Sequence + ".", 3);
                    frame.Outputs.Add(spec.Key, value);
                    frame.Sources.Add(spec.Key, Data.Object("host", spec.Host, "terminal", spec.Terminal, "executions", executions,
                        "status", status, "state", state));
                }
            }
        }
    }
}
