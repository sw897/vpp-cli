using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Vpp
{
    public static class VppSdk
    {
        public static void Initialize(string sdkRoot = null)
        {
            Configure(sdkRoot ?? Root);
            Start();
        }

        internal static string Root
        {
            get
            {
                string pointer = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sdk-root.txt");
                return Path.GetFullPath(Environment.GetEnvironmentVariable("VPP_SDK_ROOT")
                    ?? (File.Exists(pointer) ? File.ReadAllText(pointer, Data.Utf8).Trim() :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Cognex\VisionPro\VisionPro")));
            }
        }

        internal static void Configure(string root)
        {
            root = Path.GetFullPath(root);
            string binary = Path.Combine(root, "bin");
            string references = Path.Combine(root, "ReferencedAssemblies");
            if (!File.Exists(Path.Combine(references, "Cognex.VisionPro.dll")))
                throw new CliException("SDK_NOT_FOUND", root, 3);
            Environment.SetEnvironmentVariable("PATH", binary + ";" + Environment.GetEnvironmentVariable("PATH"));
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string name = new AssemblyName(args.Name).Name;
                if (!name.StartsWith("Cognex.", StringComparison.Ordinal) && name != "Microsoft.IO.RecyclableMemoryStream") return null;
                string dll = Path.Combine(binary, name + ".dll");
                if (File.Exists(dll)) return Assembly.LoadFrom(dll);
                dll = Path.Combine(references, name + ".dll");
                return File.Exists(dll) ? Assembly.LoadFrom(dll) : null;
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Start()
        {
            Cognex.Vision.Startup.Initialize(Cognex.Vision.Startup.ProductKey.VProX);
        }
    }
}
