using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Vpp
{
    internal sealed class CliException : Exception
    {
        internal readonly string Code;
        internal readonly int Exit;
        internal CliException(string code, string message, int exit = 2) : base(message)
        {
            Code = code;
            Exit = exit;
        }
    }

    internal static class Data
    {
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        internal static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 128 * 1024 * 1024, RecursionLimit = 128 };
        }

        internal static Dictionary<string, object> Object(params object[] pairs)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i < pairs.Length; i += 2) result.Add((string)pairs[i], pairs[i + 1]);
            return result;
        }

        internal static string Json(object value) { return Serializer().Serialize(value); }

        internal static object Parse(string text) { return Serializer().DeserializeObject(text); }

        internal static Dictionary<string, object> Read(string path)
        {
            return Map(Parse(File.ReadAllText(path, Utf8)), path);
        }

        internal static void Version(Dictionary<string, object> value, string field)
        {
            if (!Equals(Get(value, "schemaVersion"), 1))
                throw new CliException("SCHEMA_VERSION", field + " requires schemaVersion 1.");
        }

        internal static Dictionary<string, object> Map(object value, string field)
        {
            var result = value as Dictionary<string, object>;
            if (result == null) throw new CliException("FIELD_TYPE", field + " must be a JSON object.");
            return result;
        }

        internal static object Get(Dictionary<string, object> data, string key)
        {
            object value;
            return data.TryGetValue(key, out value) ? value : null;
        }

        internal static Dictionary<string, object> MapAt(Dictionary<string, object> data, string key)
        {
            var value = Get(data, key);
            return value == null ? Object() : Map(value, key);
        }

        internal static object[] List(Dictionary<string, object> data, string key)
        {
            object value = Get(data, key);
            if (value == null) return new object[0];
            var result = value as object[];
            if (result == null) throw new CliException("FIELD_TYPE", key + " must be a JSON array.");
            return result;
        }

        internal static string Text(Dictionary<string, object> data, string key, string fallback = null)
        {
            object value = Get(data, key);
            if (value == null) return fallback;
            var result = value as string;
            if (result == null) throw new CliException("FIELD_TYPE", key + " must be a string.");
            return result;
        }

        internal static string RequireText(Dictionary<string, object> data, string key)
        {
            string value = Text(data, key);
            if (String.IsNullOrWhiteSpace(value)) throw new CliException("FIELD_REQUIRED", key + " is required.");
            return value;
        }

        internal static bool Flag(Dictionary<string, object> data, string key, bool fallback = false)
        {
            object value = Get(data, key);
            if (value == null) return fallback;
            if (!(value is bool)) throw new CliException("FIELD_TYPE", key + " must be boolean.");
            return (bool)value;
        }

        internal static int Integer(object value, int min, int max, string field)
        {
            int number;
            if (!Int32.TryParse(Convert.ToString(value, Invariant), NumberStyles.Integer, Invariant, out number)
                || number < min || number > max)
                throw new CliException("INTEGER_RANGE", field + " must be an integer in " + min + ".." + max + ".");
            return number;
        }

        internal static void Write(string path, object value)
        {
            File.WriteAllText(path, Json(value) + Environment.NewLine, Utf8);
        }

        internal static string Hash(string path)
        {
            using (var input = File.OpenRead(path))
                return Hash(input);
        }

        internal static string Hash(Stream input)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        internal static bool Same(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        internal static string Existing(string path)
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new CliException("FILE_MISSING", full);
            return full;
        }

        internal static string Asset(string directory, string value)
        {
            return Existing(Path.IsPathRooted(value) ? value : Path.Combine(directory, value));
        }

        internal static void CheckHash(string path, string expected)
        {
            if (expected != null && !Same(Hash(path), expected))
                throw new CliException("INPUT_HASH_MISMATCH", path);
        }

        internal static string Csv(object value)
        {
            if (value == null) return "";
            string text = value is bool ? ((bool)value ? "true" : "false") : Convert.ToString(value, Invariant);
            return text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        internal static string Markdown(string value)
        {
            return (value ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }

    internal sealed class ImageInput
    {
        internal string Path;
        internal string Hash;

        internal static ImageInput[] Read(string path)
        {
            path = Data.Existing(path);
            var manifest = Data.Read(path);
            Data.Version(manifest, path);
            var images = Data.List(manifest, "images").Select(item =>
            {
                var row = Data.Map(item, "images[]");
                string input = Data.Asset(System.IO.Path.GetDirectoryName(path), Data.RequireText(row, "path"));
                string hash = Data.Hash(input);
                string expected = Data.Text(row, "sha256");
                if (expected != null && !Data.Same(hash, expected))
                    throw new CliException("INPUT_HASH_MISMATCH", input);
                return new ImageInput { Path = input, Hash = hash };
            }).ToArray();
            if (images.Length == 0) throw new CliException("NO_IMAGES", "images[] cannot be empty.");
            return images;
        }
    }
}
