using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Vpp
{
    internal sealed class Arguments
    {
        internal string Command;
        internal string Input;
        internal string Out;
        internal readonly Dictionary<string, string> Options = new Dictionary<string, string>(StringComparer.Ordinal);
        internal static readonly Dictionary<string, string[]> Rules = new Dictionary<string, string[]>
        {
            { "capabilities", new[] { "json", "tool", "probe", "evidence" } },
            { "inspect", new[] { "out", "sdk", "timeout" } },
            { "project-build", new[] { "out", "timeout" } },
            { "run-images", new[] { "out", "images", "timeout", "frame-timeout", "csv-outputs", "observe" } },
            { "diagnose", new[] { "out", "run", "notes" } },
            { "scaffold-csharp", new[] { "out", "contract" } },
            { "verify", new[] { "out", "expect" } }
        };

        internal string Get(string name, string fallback = null)
        {
            string value;
            return Options.TryGetValue(name, out value) ? value : fallback;
        }

        internal string Required(string name)
        {
            string value = Get(name);
            if (String.IsNullOrWhiteSpace(value)) throw new CliException("OPTION_REQUIRED", "--" + name + " is required.");
            return value;
        }

        internal int Seconds(string key, int fallback, int max)
        {
            return Data.Integer(Get(key, fallback.ToString(Data.Invariant)), 1, max, "--" + key);
        }

        internal bool Has(string name) { return Options.ContainsKey(name); }

        internal static Arguments Parse(string[] args)
        {
            var a = new Arguments { Command = args[0] };
            string[] permitted;
            if (!Rules.TryGetValue(a.Command, out permitted)) throw new CliException("UNKNOWN_COMMAND", a.Command);
            for (int i = 1; i < args.Length; ++i)
            {
                string word = args[i];
                if (!word.StartsWith("--", StringComparison.Ordinal))
                {
                    if (a.Input != null || a.Command == "capabilities") throw new CliException("UNEXPECTED_ARGUMENT", word);
                    a.Input = Path.GetFullPath(word);
                    continue;
                }
                string key = word.Substring(2);
                if (!permitted.Contains(key) || a.Has(key)) throw new CliException("UNKNOWN_OR_DUPLICATE_OPTION", word);
                if (key == "json" || key == "sdk" || key == "probe")
                {
                    a.Options.Add(key, "");
                    continue;
                }
                if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new CliException("OPTION_VALUE", word + " requires a value.");
                a.Options.Add(key, args[++i]);
            }
            if (a.Command != "capabilities")
            {
                if (a.Input == null) throw new CliException("INPUT_REQUIRED", a.Command + " requires an input path.");
                a.Out = Path.GetFullPath(a.Required("out"));
            }
            return a;
        }
    }

    internal static class Program
    {
        internal const string Version = "0.1.1";
        private const string Help = @"vpp " + Version + @"
  vpp --version [--json]
  vpp capabilities --json [--tool ID] [--probe] [--evidence PATH]
  vpp inspect FILE.vpp --out DIR [--sdk]
  vpp project-build SPEC.json --out DIR [--timeout SECONDS]
  vpp run-images FILE.vpp --images MANIFEST.json --out DIR [--csv-outputs NAME,NAME] [--observe SELECTORS.json]
  vpp diagnose INSPECT_DIR --out DIR [--run RUN_DIR] [--notes NOTES.md]
  vpp scaffold-csharp INSPECT_DIR --contract CONTRACT.json --out DIR
  vpp verify RUN_DIR --expect CHECKS.json --out DIR";

        [STAThread]
        private static int Main(string[] argv)
        {
            Console.OutputEncoding = Data.Utf8;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Arguments request = null;
            bool isWorker = argv.Length > 0 && argv[0] == "--sdk-worker";
            bool reserved = isWorker;
            string started = DateTime.UtcNow.ToString("o");
            var timer = Stopwatch.StartNew();
            Dictionary<string, object> result;
            int exit = 0;
            try
            {
                if (argv.Length == 0 || argv[0] == "--help" || argv[0] == "help")
                {
                    Console.WriteLine(Help);
                    return 0;
                }
                if (argv[0] == "--version" || argv[0] == "version")
                {
                    if (argv.Length == 1)
                    {
                        Console.WriteLine("vpp " + Version);
                        return 0;
                    }
                    if (argv.Length != 2 || argv[1] != "--json")
                        throw new CliException("UNEXPECTED_ARGUMENT", argv[1] == "--json" ? argv[2] : argv[1]);
                    result = Data.Object("status", "ok");
                }
                else
                {
                    string[] args = isWorker ? argv.Skip(1).ToArray() : argv;
                    request = Arguments.Parse(args);
                    if (!isWorker && request.Out != null) Reserve(request.Out);
                    reserved = true;
                    if (!isWorker && request.Command == "inspect")
                    {
                        result = StaticInspection.Read(request.Input, request.Out);
                        if (request.Has("sdk")) result["runtime"] = Worker(request, args);
                    }
                    else if (!isWorker && request.Command == "diagnose") result = Reporting.Diagnose(request);
                    else if (!isWorker && request.Command == "scaffold-csharp") result = CsharpScaffold.Generate(request);
                    else if (!isWorker && request.Command == "verify") result = Reporting.Verify(request);
                    else if (!isWorker && request.Command == "capabilities" && !request.Has("probe") && !request.Has("tool"))
                        result = Catalog.Describe(request, false);
                    else if (!isWorker) result = Worker(request, args);
                    else
                    {
                        Sdk.Configure();
                        result = DispatchSdk(request);
                    }
                    if (Data.Get(result, "status") == null) result["status"] = "ok";
                    if (Equals(Data.Get(result, "status"), "failed")) exit = 4;
                }
            }
            catch (Exception e)
            {
                Exception error = e.GetBaseException();
                var cli = error as CliException;
                exit = cli != null ? cli.Exit : (error is FormatException || error is ArgumentException ? 2 : 3);
                result = Data.Object("status", "error", "code", cli == null ? "EXECUTION_ERROR" : cli.Code,
                    "message", error.Message, "errorType", error.GetType().FullName);
            }
            result["schemaVersion"] = 1;
            result["cliVersion"] = Version;
            result["startedUtc"] = started;
            result["elapsedMs"] = timer.ElapsedMilliseconds;
            result["exitCode"] = exit;
            if (request != null && request.Out != null && reserved)
                Data.Write(Path.Combine(request.Out, isWorker ? "worker.json" : "result.json"), result);
            if (!isWorker || request == null || request.Out == null) Console.WriteLine(Data.Json(result));
            return exit;
        }

        private static void Reserve(string path)
        {
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new CliException("OUTPUT_EXISTS", "Choose an empty output directory: " + path);
            Directory.CreateDirectory(path);
            try
            {
                using (var file = new FileStream(Path.Combine(path, ".vpp-operation"), FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(file, Data.Utf8))
                    writer.Write(Process.GetCurrentProcess().Id);
            }
            catch (IOException) { throw new CliException("OUTPUT_BUSY", path); }
        }

        private static string Quote(string arg)
        {
            return "\"" + Regex.Replace(arg, @"(\\*)(""|$)", m => m.Groups[1].Value
                + m.Groups[1].Value + (m.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
        }

        private static Dictionary<string, object> Worker(Arguments request, string[] argv)
        {
            var psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--sdk-worker " + String.Join(" ", argv.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Data.Utf8,
                StandardErrorEncoding = Data.Utf8
            };
            string standardOut;
            string standardError;
            int processExit;
            using (var process = Process.Start(psi))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(request.Seconds("timeout", 180, 3600) * 1000))
                {
                    process.Kill();
                    process.WaitForExit(5000);
                    throw new CliException("WORKER_TIMEOUT", "VisionPro worker exceeded the command timeout.", 3);
                }
                processExit = process.ExitCode;
                standardOut = output.GetAwaiter().GetResult();
                standardError = errors.GetAwaiter().GetResult();
            }
            if (!String.IsNullOrWhiteSpace(standardError)) Console.Error.Write(standardError);
            if (request.Out != null && !String.IsNullOrWhiteSpace(standardOut))
                File.WriteAllText(Path.Combine(request.Out, "worker.stdout.txt"), standardOut, Data.Utf8);
            Dictionary<string, object> result;
            string report = request.Out == null ? null : Path.Combine(request.Out, "worker.json");
            if (report != null && File.Exists(report)) result = Data.Read(report);
            else if (request.Out == null && !String.IsNullOrWhiteSpace(standardOut))
                result = Data.Map(Data.Parse(standardOut.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Last()), "worker stdout");
            else throw new CliException("WORKER_EXIT", "VisionPro worker exited " + processExit + " without a result.", 3);
            if (processExit != 0)
                throw new CliException(Data.Text(result, "code", "WORKER_EXIT"), Data.Text(result, "message", "VisionPro worker failed."), processExit);
            return result;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<string, object> DispatchSdk(Arguments request)
        {
            if (request.Command == "capabilities") return Catalog.Describe(request, true);
            Sdk.Initialize();
            switch (request.Command)
            {
                case "project-build": return ProjectBuilder.Build(request);
                case "inspect": return NativeInspection.Read(request);
                case "run-images": return RunImages.Execute(request);
                default: throw new CliException("WORKER_COMMAND", request.Command);
            }
        }
    }
}
