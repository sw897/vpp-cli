using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.ImageFile;

namespace Vpp
{
    internal static class Sdk
    {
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
        internal static string References { get { return Path.Combine(Root, "ReferencedAssemblies"); } }
        internal static string Binary { get { return Path.Combine(Root, "bin"); } }
        internal static string Core { get { return Path.Combine(References, "Cognex.VisionPro.dll"); } }

        internal static Dictionary<string, object> VersionInfo()
        {
            return Data.Object("root", Root, "installed", File.Exists(Core),
                "assemblyVersion", File.Exists(Core) ? AssemblyName.GetAssemblyName(Core).Version.ToString() : null,
                "fileVersion", File.Exists(Core) ? FileVersionInfo.GetVersionInfo(Core).FileVersion : null,
                "productVersion", DisplayVersion());
        }

        private static string DisplayVersion()
        {
            const string keyName = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
            using (var list = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyName))
            {
                if (list == null) return null;
                foreach (string name in list.GetSubKeyNames())
                using (var item = list.OpenSubKey(name))
                {
                    string title = item == null ? null : item.GetValue("DisplayName") as string;
                    if (title != null && title.StartsWith("Cognex VisionPro x64 (R)", StringComparison.Ordinal))
                        return item.GetValue("DisplayVersion") as string;
                }
            }
            return null;
        }

        internal static void Configure()
        {
            if (!File.Exists(Core)) throw new CliException("SDK_NOT_FOUND", Root, 3);
            Environment.SetEnvironmentVariable("PATH", Binary + ";" + Environment.GetEnvironmentVariable("PATH"));
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string name = new AssemblyName(args.Name).Name;
                if (!name.StartsWith("Cognex.", StringComparison.Ordinal) && name != "Microsoft.IO.RecyclableMemoryStream") return null;
                string dll = Path.Combine(Binary, name + ".dll");
                if (File.Exists(dll)) return Assembly.LoadFrom(dll);
                dll = Path.Combine(References, name + ".dll");
                return File.Exists(dll) ? Assembly.LoadFrom(dll) : null;
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Initialize()
        {
            Cognex.Vision.Startup.Initialize(Cognex.Vision.Startup.ProductKey.VProX);
        }

        internal static IEnumerable<string> Assemblies()
        {
            return Directory.Exists(References) ? Directory.EnumerateFiles(References, "Cognex.VisionPro*.dll")
                .Where(path => !Path.GetFileName(path).Contains(".Interop.") && !Path.GetFileName(path).Contains(".Controls"))
                .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase) : Enumerable.Empty<string>();
        }

        internal static Type Resolve(string name)
        {
            var builtins = new Dictionary<string, Type>(StringComparer.Ordinal)
            {
                { "double", typeof(double) }, { "int", typeof(int) }, { "long", typeof(long) }, { "bool", typeof(bool) },
                { "string", typeof(string) }, { "float", typeof(float) }, { "image", typeof(ICogImage) }, { "object", typeof(object) }
            };
            Type type;
            if (builtins.TryGetValue(name, out type)) return type;
            if (!name.StartsWith("Cognex.VisionPro.", StringComparison.Ordinal))
                throw new CliException("SDK_TYPE", "Use a supported scalar alias or a complete installed SDK type: " + name);
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!assembly.GetName().Name.StartsWith("Cognex.VisionPro", StringComparison.Ordinal)) continue;
                type = assembly.GetType(name, false);
                if (type != null && type.IsVisible) return type;
            }
            foreach (string dll in Assemblies())
            {
                try { type = Assembly.LoadFrom(dll).GetType(name, false); }
                catch (FileNotFoundException) { continue; }
                catch (FileLoadException) { continue; }
                catch (BadImageFormatException) { continue; }
                if (type != null && type.IsVisible) return type;
            }
            throw new CliException("SDK_TYPE", "SDK type unavailable: " + name);
        }

        internal static ICogImage LoadImage(string path)
        {
            using (var file = new CogImageFile())
            {
                file.Open(path, CogImageFileModeConstants.Read);
                if (file.Count != 1) throw new CliException("TRAIN_IMAGE_COUNT", "Expected a single image: " + path);
                return file[0];
            }
        }
    }

    internal sealed class TemplateEntry
    {
        internal string Id;
        internal string File;
        internal string Name { get { return Path.GetFileNameWithoutExtension(File); } }

        internal ICogTool Create(out string form)
        {
            object value = CogSerializer.LoadObjectFromFile(File);
            var type = value as Type;
            form = type == null ? "instance-template" : "type-template";
            if (type != null && !type.IsAbstract && typeof(ICogTool).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null)
                value = Activator.CreateInstance(type);
            var tool = value as ICogTool;
            if (tool == null) throw new CliException("TEMPLATE_ROOT", Id + " must produce an ICogTool.", 3);
            return tool;
        }

        internal static TemplateEntry[] List()
        {
            string root = Path.Combine(Sdk.Binary, "Templates", "Tools");
            if (!Directory.Exists(root)) return new TemplateEntry[0];
            return Directory.EnumerateFiles(root, "*.vtt", SearchOption.AllDirectories).OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                .Select(file => new TemplateEntry { File = file, Id = file.Substring(root.Length + 1).Replace('\\', '/') }).ToArray();
        }

        internal static TemplateEntry Select(TemplateEntry[] entries, string id)
        {
            id = id.Replace('\\', '/');
            var matches = entries.Where(entry => Data.Same(entry.Id, id)).ToArray();
            if (matches.Length == 0)
                matches = entries.Where(entry => Data.Same(entry.Name, id) || Data.Same(entry.Name + ".vtt", id)).ToArray();
            if (matches.Length != 1)
                throw new CliException(matches.Length == 0 ? "TEMPLATE_MISSING" : "TEMPLATE_AMBIGUOUS",
                    "Use an installed template identifier for " + id + (matches.Length > 1 ? ": " + String.Join(", ", matches.Select(e => e.Id)) : "."));
            return matches[0];
        }

        internal Dictionary<string, object> Describe()
        {
            return Data.Object("id", Id, "name", Name, "discovered", true,
                "instantiated", "unverified", "reopened", "unverified", "executed", "unverified");
        }
    }

    internal static class Catalog
    {
        internal static Dictionary<string, object> Describe(Arguments request, bool sdkProcess)
        {
            var entries = TemplateEntry.List();
            var evidence = request.Has("evidence") ? Data.Read(Data.Existing(request.Get("evidence"))) : Data.Object();
            if (request.Has("evidence")) Data.Version(evidence, "capability evidence");
            var sdk = Sdk.VersionInfo();
            var verified = Data.Same(Data.Text(evidence, "sdkAssemblyVersion"), Data.Text(sdk, "assemblyVersion"))
                && Data.Same(Data.Text(evidence, "sdkProductVersion"), Data.Text(sdk, "productVersion"))
                ? Data.MapAt(evidence, "templates") : Data.Object();
            if (request.Has("probe") && !request.Has("tool"))
                throw new CliException("PROBE_TOOL_REQUIRED", "Choose --tool for a native instantiation probe.");
            TemplateEntry[] selected = request.Has("tool")
                ? new[] { TemplateEntry.Select(entries, request.Get("tool")) } : entries;
            var tools = new List<object>();
            foreach (var entry in selected)
            {
                var row = entry.Describe();
                if (verified.ContainsKey(entry.Id))
                {
                    var item = Data.Map(verified[entry.Id], entry.Id);
                    if (Data.Same(Data.Text(item, "templateSha256"), Data.Hash(entry.File)))
                    {
                        foreach (string phase in new[] { "instantiated", "reopened", "executed" })
                            if (item.ContainsKey(phase)) row[phase] = item[phase];
                        row["evidence"] = Data.Get(item, "sources");
                    }
                }
                if (sdkProcess && request.Has("tool"))
                {
                    row["sha256"] = Data.Hash(entry.File);
                    Type type = null;
                    if (request.Has("probe"))
                    {
                        Sdk.Initialize();
                        string form;
                        var native = entry.Create(out form);
                        type = native.GetType();
                        row["instantiated"] = "verified";
                        row["form"] = form;
                        var disposable = native as IDisposable;
                        if (disposable != null) disposable.Dispose();
                    }
                    else type = FindType(entry.Name);
                    if (type != null) row["metadata"] = Members(type);
                    else row["metadataStatus"] = "use --probe to resolve this template's runtime type";
                }
                tools.Add(row);
            }
            return Data.Object("sdk", sdk, "templateCount", entries.Length, "tools", tools,
                "modes", Data.Object("build", "single-job-file-toolblock", "run", "single-job-file",
                "inspect", new[] { "saved-state", "sdk-readback" }, "multiJobExecution", "unsupported", "hardwareAcquisition", "unsupported"));
        }

        private static Type FindType(string name)
        {
            foreach (string dll in Sdk.Assemblies())
            {
                try
                {
                    var assembly = Assembly.LoadFrom(dll);
                    Type found = assembly.GetExportedTypes().FirstOrDefault(t => t.Name == name && typeof(ICogTool).IsAssignableFrom(t));
                    if (found != null) return found;
                }
                catch (ReflectionTypeLoadException) { }
                catch (FileNotFoundException) { }
                catch (BadImageFormatException) { }
            }
            return null;
        }

        private static object Members(Type type)
        {
            string ass = type.Assembly.GetName().Name;
            string file = Path.Combine(Sdk.References, ass + ".xml");
            var xml = new Dictionary<string, string>(StringComparer.Ordinal);
            if (File.Exists(file))
            {
                using (var reader = XmlReader.Create(file, new XmlReaderSettings { XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit }))
                foreach (var element in XDocument.Load(reader).Descendants("member"))
                {
                    var property = element.Attribute("name");
                    if (property == null || element.Element("summary") == null) continue;
                    string name = property.Value;
                    if (name.StartsWith("P:" + type.FullName + ".", StringComparison.Ordinal)
                        || name.StartsWith("M:" + type.FullName + ".", StringComparison.Ordinal))
                        xml[name] = Regex.Replace(element.Element("summary").Value.Trim(), @"\s+", " ");
                }
            }
            return Data.Object("type", type.FullName, "assembly", ass, "documentation", File.Exists(file) ? file : null,
                "properties", type.GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(p => p.Name).Select(p =>
                    Data.Object("name", p.Name, "type", p.PropertyType.FullName, "readable", p.GetGetMethod() != null, "writable", p.GetSetMethod() != null,
                        "terminalCandidate", p.GetIndexParameters().Length == 0 && p.GetGetMethod() != null,
                        "summary", xml.ContainsKey("P:" + type.FullName + "." + p.Name) ? xml["P:" + type.FullName + "." + p.Name] : null)).ToArray(),
                "methods", type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                    .OrderBy(m => m.Name).Select(m => Data.Object("name", m.Name, "returnType", m.ReturnType.FullName,
                    "parameters", m.GetParameters().Select(p => Data.Object("name", p.Name, "type", p.ParameterType.FullName)).ToArray())).ToArray(),
                "memberDocs", xml);
        }
    }
}
