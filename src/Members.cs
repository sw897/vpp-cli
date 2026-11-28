using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Vpp
{
    internal static class Members
    {
        private static readonly Regex Segment = new Regex(@"^([A-Za-z_][A-Za-z0-9_]*)(?:\[([^\[\]]+)\])?(\(\))?$", RegexOptions.CultureInvariant);

        internal static object Get(object target, string path)
        {
            if (String.IsNullOrEmpty(path)) return target;
            foreach (string segment in path.Split('.'))
            {
                var name = Segment.Match(segment);
                if (!name.Success) throw new CliException("MEMBER_PATH", path);
                if (target == null) return null;
                if (name.Groups[3].Success && !name.Groups[2].Success)
                {
                    var method = target.GetType().GetMethod(name.Groups[1].Value, BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (method == null) throw new CliException("MEMBER_MISSING", path);
                    target = method.Invoke(target, null);
                    continue;
                }
                var property = Property(target, name.Groups[1].Value);
                var indexes = property.GetIndexParameters();
                if (name.Groups[2].Success && indexes.Length == 1)
                {
                    target = property.GetValue(target, new[] { Index(name.Groups[2].Value, indexes[0].ParameterType) });
                    continue;
                }
                target = property.GetValue(target, null);
                if (name.Groups[2].Success) target = At(target, name.Groups[2].Value);
            }
            return target;
        }

        internal static object TryGet(object target, string path)
        {
            try { return Get(target, path); }
            catch (Exception) { return null; }
        }

        private static object Index(string value, Type type)
        {
            value = value.Trim('"', '\'', ' ');
            return type == typeof(string) ? (object)value : Convert.ChangeType(value, type, Data.Invariant);
        }

        private static object At(object target, string name)
        {
            if (target == null) return null;
            int n;
            if (target is IList && Int32.TryParse(name, out n)) return ((IList)target)[n];
            var candidates = target.GetType().GetProperties().Where(p => p.Name == "Item" && p.GetIndexParameters().Length == 1);
            bool numeric = Int32.TryParse(name, out n);
            var property = candidates.FirstOrDefault(p => p.GetIndexParameters()[0].ParameterType == (numeric ? typeof(int) : typeof(string)));
            if (property == null) throw new CliException("MEMBER_INDEXER", target.GetType().FullName + "[" + name + "]");
            return property.GetValue(target, new[] { Index(name, property.GetIndexParameters()[0].ParameterType) });
        }

        private static PropertyInfo Property(object target, string name)
        {
            var property = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (property == null) throw new CliException("MEMBER_MISSING", target.GetType().FullName + "." + name);
            return property;
        }

        internal static void Set(object target, string path, object value, bool raw = false)
        {
            int index = path.LastIndexOf('.');
            object owner = index < 0 ? target : Get(target, path.Substring(0, index));
            string leaf = path.Substring(index + 1);
            if (owner == null) throw new CliException("MEMBER_NULL", path);
            var prop = Property(owner, leaf);
            if (prop.GetSetMethod() == null || prop.GetIndexParameters().Length != 0)
                throw new CliException("MEMBER_READ_ONLY", path);
            prop.SetValue(owner, raw ? value : ConvertValue(value, prop.PropertyType), null);
        }

        internal static object ConvertValue(object value, Type type)
        {
            Type nullable = Nullable.GetUnderlyingType(type);
            if (value == null)
            {
                if (!type.IsValueType || nullable != null) return null;
                throw new CliException("VALUE_NULL", type.FullName);
            }
            type = nullable ?? type;
            var obj = value as Dictionary<string, object>;
            if (obj != null)
            {
                Type concrete = Sdk.Resolve(Data.RequireText(obj, "$type"));
                if (!type.IsAssignableFrom(concrete) || concrete.IsAbstract)
                    throw new CliException("VALUE_TYPE", concrete.FullName + " cannot be assigned to " + type.FullName);
                object created = Activator.CreateInstance(concrete);
                foreach (var pair in Data.MapAt(obj, "set")) Set(created, pair.Key, pair.Value);
                return created;
            }
            if (type.IsInstanceOfType(value)) return value;
            if (type.IsEnum && value is string) return Enum.Parse(type, (string)value, false);
            if (type == typeof(string) || type == typeof(bool) || type.IsEnum || !IsNumeric(type) || !IsNumeric(value.GetType()))
                throw new CliException("VALUE_TYPE", value.GetType().Name + " cannot be assigned to " + type.FullName);
            if (IsIntegral(type) && Decimal.Truncate(Convert.ToDecimal(value, Data.Invariant)) != Convert.ToDecimal(value, Data.Invariant))
                throw new CliException("VALUE_TYPE", "A whole number is required for " + type.FullName);
            return Convert.ChangeType(value, type, Data.Invariant);
        }

        internal static bool IsNumeric(Type type)
        {
            return IsIntegral(type) || type == typeof(float) || type == typeof(double) || type == typeof(decimal);
        }

        private static bool IsIntegral(Type type)
        {
            return type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
                type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
        }

        internal static object Call(object owner, string method, object[] args)
        {
            if (owner == null || !owner.GetType().FullName.StartsWith("Cognex.VisionPro.", StringComparison.Ordinal))
                throw new CliException("PREPARE_TARGET", "Use an installed SDK instance.");
            var candidates = new List<Tuple<MethodInfo, object[]>>();
            foreach (var candidate in owner.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (candidate.Name != method || candidate.ContainsGenericParameters || candidate.IsSpecialName
                    || candidate.DeclaringType == typeof(object) || candidate.GetParameters().Length != args.Length) continue;
                try
                {
                    var parameters = candidate.GetParameters();
                    var converted = args.Select((value, i) => ConvertValue(value, parameters[i].ParameterType)).ToArray();
                    candidates.Add(Tuple.Create(candidate, converted));
                }
                catch (ArgumentException) { }
                catch (CliException) { }
                catch (InvalidCastException) { }
                catch (OverflowException) { }
            }
            if (candidates.Count != 1) throw new CliException("PREPARE_METHOD", "Expected one matching overload for " + method + ".");
            return candidates[0].Item1.Invoke(owner, candidates[0].Item2);
        }
    }
}
