using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Vpp
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Data.Utf8;
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                if (args.Length < 2 || args.Length > 4)
                    throw new CliException("USAGE", "VppSample.exe VPP_FILE IMAGES.json [INPUTS.json|-] [FRAME_TIMEOUT_SECONDS]");
                VppSdk.Initialize();
                return Run(args);
            }
            catch (Exception error)
            {
                var failure = error.GetBaseException();
                var cli = failure as CliException;
                Console.Error.WriteLine(Data.Json(Data.Object("status", "error", "code", cli == null ? "EXECUTION_ERROR" : cli.Code,
                    "message", failure.Message)));
                return cli == null ? 3 : cli.Exit;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run(string[] args)
        {
            var images = ImageInput.Read(args[1]);
            var inputs = args.Length >= 3 && args[2] != "-" ? Data.Read(Data.Existing(args[2])) : null;
            int timeout = args.Length == 4 ? Data.Integer(args[3], 1, 600, "frame timeout") : 30;
            int exit = 0;
            using (var caller = new VppCaller(args[0]))
            {
                foreach (var image in images)
                {
                    Data.CheckHash(image.Path, image.Hash);
                    var frame = caller.RunImage(image.Path, inputs, timeout);
                    Console.WriteLine(Data.Json(Data.Object("schemaVersion", 1, "inputSha256", caller.VppSha256, "job", caller.JobName,
                        "sequence", frame.Sequence, "image", frame.Image, "imageSha256", frame.ImageSha256, "acquiredSha256", frame.AcquiredSha256,
                        "iterations", frame.Iterations, "stopped", frame.Stopped, "acquisitionStatus", frame.AcquisitionStatus,
                        "jobStatus", frame.JobStatus, "rootStatus", frame.RootStatus, "executionError", frame.ExecutionError,
                        "outputs", frame.Outputs, "sources", frame.Sources)));
                    if (frame.ExecutionError) exit = 3;
                }
            }
            return exit;
        }
    }
}
