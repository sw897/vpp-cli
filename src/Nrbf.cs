using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Vpp
{
    // Decodes records as data. No assembly loading or CLR deserialization is used.
    internal sealed class Nrbf
    {
        internal sealed class Node
        {
            internal int Id;
            internal string Type;
            internal readonly Dictionary<string, object> Fields = Data.Object();
        }

        private sealed class Metadata
        {
            internal string Name;
            internal string[] Members;
            internal byte[] Kinds;
            internal byte[] PrimitiveTypes;
        }

        internal sealed class Ref
        {
            internal readonly int Id;
            internal Ref(int id) { Id = id; }
        }

        private sealed class NullSpan
        {
            internal int Count;
        }

        private readonly BinaryReader read;
        private readonly Dictionary<int, Metadata> metadata = new Dictionary<int, Metadata>();
        internal readonly Dictionary<int, object> Records = new Dictionary<int, object>();
        internal readonly Dictionary<int, string> Libraries = new Dictionary<int, string>();
        internal int Root;
        private int depth;
        private const int MaxObjects = 400000;
        private const int MaxStringBytes = 16 * 1024 * 1024;

        private Nrbf(Stream input)
        {
            read = new BinaryReader(input, Data.Utf8, true);
        }

        internal static Nrbf Decode(Stream input)
        {
            var parser = new Nrbf(input);
            if (parser.read.ReadByte() != 0) throw new InvalidDataException("No binary persistence header.");
            parser.Root = parser.read.ReadInt32();
            parser.read.ReadInt32(); // header ID
            int major = parser.read.ReadInt32();
            int minor = parser.read.ReadInt32();
            if (major != 1 || minor != 0) throw new InvalidDataException("Unexpected binary persistence version.");
            while (true)
            {
                byte kind = parser.read.ReadByte();
                if (kind == 11) break;
                parser.Record(kind);
            }
            return parser;
        }

        internal object Resolve(object value)
        {
            var reference = value as Ref;
            object record;
            return reference == null ? value : (Records.TryGetValue(reference.Id, out record) ? record : null);
        }

        private void Add(int id, object value)
        {
            if (Records.Count >= MaxObjects) throw new InvalidDataException("Object count limit exceeded.");
            if (id == 0) throw new InvalidDataException("Invalid object ID.");
            Records.Add(id, value);
        }

        private string Text()
        {
            int length = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                byte part = read.ReadByte();
                if (shift == 28 && part > 7) throw new InvalidDataException("Invalid string size.");
                length |= (part & 0x7f) << shift;
                if (length > MaxStringBytes) throw new InvalidDataException("String limit exceeded.");
                if ((part & 0x80) != 0) continue;
                byte[] bytes = read.ReadBytes(length);
                if (bytes.Length != length) throw new EndOfStreamException();
                return Data.Utf8.GetString(bytes);
            }
            throw new InvalidDataException("Invalid string header.");
        }

        private int Count(int maximum)
        {
            int size = read.ReadInt32();
            if (size < 0 || size > maximum) throw new InvalidDataException("Bounds exceeded at " + read.BaseStream.Position + ".");
            return size;
        }

        private object NextObject()
        {
            byte kind;
            do
            {
                kind = read.ReadByte();
                if (kind == 12) Record(kind);
            } while (kind == 12);
            if (kind == 11 || kind == 0) throw new InvalidDataException("Unexpected record at member.");
            return Record(kind);
        }

        private object Record(byte kind)
        {
            if (++depth > 192) throw new InvalidDataException("Nesting limit exceeded.");
            try
            {
                switch (kind)
                {
                    case 1: return ClassById();
                    case 2: case 3: case 4: case 5: return Class(kind);
                    case 6:
                        int id = read.ReadInt32();
                        Add(id, Text());
                        return new Ref(id);
                    case 7: return GeneralArray();
                    case 8: return Primitive(read.ReadByte());
                    case 9: return new Ref(read.ReadInt32());
                    case 10: return null;
                    case 12: Libraries.Add(read.ReadInt32(), Text()); return null;
                    case 13: return new NullSpan { Count = read.ReadByte() };
                    case 14: return new NullSpan { Count = Count(Int32.MaxValue) };
                    case 15: case 16: case 17:
                        int array = read.ReadInt32();
                        int count = Count(Int32.MaxValue);
                        return Array(array, count, kind == 15 ? (int)read.ReadByte() : -1);
                    default: throw new InvalidDataException("Record " + kind + " at byte " + (read.BaseStream.Position - 1) + " is unsupported.");
                }
            }
            finally { --depth; }
        }

        private object ClassById()
        {
            int id = read.ReadInt32(), reference = read.ReadInt32();
            Metadata basis;
            if (!metadata.TryGetValue(reference, out basis)) throw new InvalidDataException("Missing class metadata: " + reference);
            return ClassBody(id, basis);
        }

        private object Class(byte kind)
        {
            int id = read.ReadInt32();
            string name = Text();
            int count = Count(16384);
            var meta = new Metadata { Name = name, Members = new string[count], Kinds = new byte[count], PrimitiveTypes = new byte[count] };
            for (int i = 0; i < count; i++) meta.Members[i] = Text();
            if (kind == 4 || kind == 5)
            {
                for (int i = 0; i < count; i++) meta.Kinds[i] = read.ReadByte();
                for (int i = 0; i < count; i++) meta.PrimitiveTypes[i] = TypeDetail(meta.Kinds[i]);
            }
            else for (int i = 0; i < count; i++) meta.Kinds[i] = 2;
            if (kind == 3 || kind == 5) read.ReadInt32(); // library ID
            metadata.Add(id, meta);
            return ClassBody(id, meta);
        }

        private object ClassBody(int id, Metadata spec)
        {
            var node = new Node { Id = id, Type = spec.Name };
            Add(id, node);
            for (int i = 0; i < spec.Members.Length; i++)
            {
                object field = spec.Kinds[i] == 0 ? Primitive(spec.PrimitiveTypes[i]) : NextObject();
                if (field is NullSpan) throw new InvalidDataException("Null run outside array.");
                node.Fields.Add(spec.Members[i], field);
            }
            return new Ref(id);
        }

        private byte TypeDetail(byte kind)
        {
            switch (kind)
            {
                case 0: case 7: return read.ReadByte();
                case 3: Text(); break;
                case 4: Text(); read.ReadInt32(); break;
                case 1: case 2: case 5: case 6: break;
                default: throw new InvalidDataException("Unknown member type " + kind + ".");
            }
            return 0;
        }

        private object GeneralArray()
        {
            int id = read.ReadInt32();
            byte shape = read.ReadByte();
            if (shape > 5) throw new InvalidDataException("Unknown array shape.");
            int rank = Count(32);
            long count = 1;
            for (int i = 0; i < rank; ++i)
            {
                count *= Count(Int32.MaxValue);
                if (count > Int32.MaxValue) throw new InvalidDataException("Array size limit exceeded.");
            }
            if (shape >= 3) for (int i = 0; i < rank; ++i) read.ReadInt32();
            byte type = read.ReadByte();
            byte detail = TypeDetail(type);
            return Array(id, (int)count, type == 0 ? detail : -1);
        }

        private object Array(int id, int count, int primitive)
        {
            var values = new List<object>(Math.Min(count, 128));
            Add(id, values);
            if (primitive >= 0)
            {
                int width;
                if (FixedWidth.TryGetValue(primitive, out width) && count > 128)
                {
                    long bytes = (long)width * count;
                    if (bytes > read.BaseStream.Length - read.BaseStream.Position) throw new EndOfStreamException();
                    read.BaseStream.Seek(bytes, SeekOrigin.Current);
                    return new Ref(id);
                }
                if (count > 1000000) throw new InvalidDataException("Variable primitive array limit exceeded.");
                for (int i = 0; i < count; ++i) values.Add(Primitive(primitive));
                return new Ref(id);
            }
            int position = 0;
            while (position < count)
            {
                var item = NextObject();
                var empty = item as NullSpan;
                if (empty != null)
                {
                    if (empty.Count < 1 || empty.Count > count - position) throw new InvalidDataException("Invalid null array span.");
                    int retained = Math.Min(empty.Count, Math.Max(0, 65536 - values.Count));
                    for (int i = 0; i < retained; ++i) values.Add(null);
                    position += empty.Count;
                }
                else
                {
                    if (values.Count < 65536) values.Add(item);
                    ++position;
                }
            }
            return new Ref(id);
        }

        private static readonly Dictionary<int, int> FixedWidth = new Dictionary<int, int>
        {
            { 1, 1 }, { 2, 1 }, { 6, 8 }, { 7, 2 }, { 8, 4 }, { 9, 8 }, { 10, 1 },
            { 11, 4 }, { 12, 8 }, { 13, 8 }, { 14, 2 }, { 15, 4 }, { 16, 8 }
        };

        private object Primitive(int primitive)
        {
            switch (primitive)
            {
                case 1: return read.ReadBoolean();
                case 2: return read.ReadByte();
                case 3: return read.ReadChar();
                case 5: return Text();
                case 6: return read.ReadDouble();
                case 7: return read.ReadInt16();
                case 8: return read.ReadInt32();
                case 9: case 12: case 13: return read.ReadInt64();
                case 10: return read.ReadSByte();
                case 11: return read.ReadSingle();
                case 14: return read.ReadUInt16();
                case 15: return read.ReadUInt32();
                case 16: return read.ReadUInt64();
                case 17: return null;
                case 18: return Text();
                default: throw new InvalidDataException("Primitive type " + primitive + " is unsupported.");
            }
        }
    }
}
