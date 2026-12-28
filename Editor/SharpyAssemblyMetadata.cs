namespace Sharpy.Unity.Editor
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;

    /// <summary>
    /// Reads a managed DLL's metadata tables (ECMA-335 II.22-II.25) from its
    /// bytes. The file is what sharpyc compiles against; the assembly loaded in
    /// the editor can be an older build of it, or none (a player-only plugin),
    /// and System.Reflection.Metadata is not available to editor scripts.
    /// </summary>
    internal sealed class SharpyAssemblyMetadata
    {
        private const int MethodDefTable = 0x06;
        private const int FieldRvaTable = 0x1D;
        private const int AssemblyRefTable = 0x23;

        // By path, for as long as the file stays the same: a compile check runs
        // on every editor focus, and the modules add up to about 10 MB.
        private static readonly Dictionary<string, (DateTime Written, long Length, List<string> Value)> DependencyCache =
            new Dictionary<string, (DateTime Written, long Length, List<string> Value)>(StringComparer.Ordinal);

        private static readonly Dictionary<string, (DateTime Written, long Length, string Value)> IdentityCache =
            new Dictionary<string, (DateTime Written, long Length, string Value)>(StringComparer.Ordinal);

        // The columns of every table up to AssemblyRef: a byte count, a heap
        // (S, G, B), or the kind of row index (see Indexes).
        private static readonly string[] Columns =
        {
            /* 00 Module */ "2 S G G G",
            /* 01 TypeRef */ "ResolutionScope S S",
            /* 02 TypeDef */ "4 S S TypeDefOrRef Field MethodDef",
            /* 03 FieldPtr */ "Field",
            /* 04 Field */ "2 S B",
            /* 05 MethodPtr */ "MethodDef",
            /* 06 MethodDef */ "4 2 2 S B Param",
            /* 07 ParamPtr */ "Param",
            /* 08 Param */ "2 2 S",
            /* 09 InterfaceImpl */ "TypeDef TypeDefOrRef",
            /* 0A MemberRef */ "MemberRefParent S B",
            /* 0B Constant */ "2 HasConstant B",
            /* 0C CustomAttribute */ "HasCustomAttribute CustomAttributeType B",
            /* 0D FieldMarshal */ "HasFieldMarshal B",
            /* 0E DeclSecurity */ "2 HasDeclSecurity B",
            /* 0F ClassLayout */ "2 4 TypeDef",
            /* 10 FieldLayout */ "4 Field",
            /* 11 StandAloneSig */ "B",
            /* 12 EventMap */ "TypeDef Event",
            /* 13 EventPtr */ "Event",
            /* 14 Event */ "2 S TypeDefOrRef",
            /* 15 PropertyMap */ "TypeDef Property",
            /* 16 PropertyPtr */ "Property",
            /* 17 Property */ "2 S B",
            /* 18 MethodSemantics */ "2 MethodDef HasSemantics",
            /* 19 MethodImpl */ "TypeDef MethodDefOrRef MethodDefOrRef",
            /* 1A ModuleRef */ "S",
            /* 1B TypeSpec */ "B",
            /* 1C ImplMap */ "2 MemberForwarded S ModuleRef",
            /* 1D FieldRVA */ "4 Field",
            /* 1E EncLog */ "4 4",
            /* 1F EncMap */ "4",
            /* 20 Assembly */ "4 2 2 2 2 4 B S S",
            /* 21 AssemblyProcessor */ "4",
            /* 22 AssemblyOS */ "4 4 4",
            /* 23 AssemblyRef */ "2 2 2 2 4 B S S B",
        };

        // Tag bits, then the tables the index can point into. A plain index
        // has no tag and one table.
        private static readonly Dictionary<string, int[]> Indexes = new Dictionary<string, int[]>
        {
            ["TypeDef"] = new[] { 0, 0x02 },
            ["Field"] = new[] { 0, 0x04 },
            ["MethodDef"] = new[] { 0, 0x06 },
            ["Param"] = new[] { 0, 0x08 },
            ["Event"] = new[] { 0, 0x14 },
            ["Property"] = new[] { 0, 0x17 },
            ["ModuleRef"] = new[] { 0, 0x1A },
            ["TypeDefOrRef"] = new[] { 2, 0x02, 0x01, 0x1B },
            ["HasConstant"] = new[] { 2, 0x04, 0x08, 0x17 },
            ["HasCustomAttribute"] = new[]
            {
                5, 0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14,
                0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B,
            },
            ["HasFieldMarshal"] = new[] { 1, 0x04, 0x08 },
            ["HasDeclSecurity"] = new[] { 2, 0x02, 0x06, 0x20 },
            ["MemberRefParent"] = new[] { 3, 0x02, 0x01, 0x1A, 0x06, 0x1B },
            ["HasSemantics"] = new[] { 1, 0x14, 0x17 },
            ["MethodDefOrRef"] = new[] { 1, 0x06, 0x0A },
            ["MemberForwarded"] = new[] { 1, 0x04, 0x06 },
            ["CustomAttributeType"] = new[] { 3, 0x06, 0x0A },
            ["ResolutionScope"] = new[] { 2, 0x00, 0x1A, 0x23, 0x01 },
        };

        private readonly byte[] image;
        private readonly int[] rowCounts = new int[64];
        private readonly int heapSizes;
        private readonly int tablesStart;
        private readonly (int Start, int Size) tableStream;
        private readonly (int Start, int Size) strings;
        private readonly (int Start, int Size) blobs;

        // Finds the metadata streams. Throws ArgumentException, or
        // IndexOutOfRangeException when an offset leads outside the image, for
        // anything but a managed DLL.
        private SharpyAssemblyMetadata(byte[] image)
        {
            this.image = image;
            int coff = Int32(0x3C) + 4;

            if (Int32(coff - 4) != 0x00004550) // "PE\0\0"
            {
                throw new ArgumentException("Not a PE file.");
            }

            int optional = coff + 20;
            bool pe32Plus = UInt16(optional) == 0x20B;
            int sections = optional + UInt16(coff + 16);
            int sectionCount = UInt16(coff + 2);
            int cliHeaderRva = Int32(optional + (pe32Plus ? 112 : 96) + 14 * 8);

            if (cliHeaderRva == 0)
            {
                throw new ArgumentException("A native DLL.");
            }

            int cliHeader = FileOffset(cliHeaderRva, sections, sectionCount);
            int root = FileOffset(Int32(cliHeader + 8), sections, sectionCount);
            int position = root + 16 + Int32(root + 12);
            int streamCount = UInt16(position + 2);
            position += 4;

            for (int i = 0; i < streamCount; i++)
            {
                var stream = (root + Int32(position), Int32(position + 4));
                string name = NullTerminated(position + 8);

                if (name == "#~" || name == "#-")
                {
                    tableStream = stream;
                }
                else if (name == "#Strings")
                {
                    strings = stream;
                }
                else if (name == "#Blob")
                {
                    blobs = stream;
                }

                position += 8 + ((name.Length + 4) & ~3);
            }

            if (tableStream.Size == 0)
            {
                throw new ArgumentException("No metadata tables.");
            }

            heapSizes = image[tableStream.Start + 6];
            ulong present = BitConverter.ToUInt64(image, tableStream.Start + 8);
            position = tableStream.Start + 24;

            for (int table = 0; table < rowCounts.Length; table++)
            {
                if ((present >> table & 1) != 0)
                {
                    rowCounts[table] = Int32(position);
                    position += 4;
                }
            }

            // Bit 0x40: four bytes of extra data follow the row counts.
            tablesStart = position + ((heapSizes & 0x40) != 0 ? 4 : 0);
        }

        /// <summary>
        /// <see cref="ReferencedAssemblies"/> of a file; none when it is missing
        /// or locked.
        /// </summary>
        public static List<string> DependenciesOnDisk(string path)
        {
            return Cached(DependencyCache, path, ReferencedAssemblies, new List<string>());
        }

        /// <summary><see cref="Identity"/> of a file; "missing" when it is missing or locked.</summary>
        public static string IdentityOnDisk(string path)
        {
            return Cached(IdentityCache, path, Identity, "missing");
        }

        private static T Cached<T>(
            Dictionary<string, (DateTime Written, long Length, T Value)> cache,
            string path,
            Func<byte[], T> read,
            T unreadable)
        {
            try
            {
                var file = new FileInfo(path);

                if (!cache.TryGetValue(path, out var entry)
                    || entry.Written != file.LastWriteTimeUtc
                    || entry.Length != file.Length)
                {
                    entry = (file.LastWriteTimeUtc, file.Length, read(File.ReadAllBytes(path)));
                    cache[path] = entry;
                }

                return entry.Value;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return unreadable;
            }
        }

        /// <summary>
        /// A hash that changes when what a compiler can see of the DLL does:
        /// its metadata, without the method bodies, their addresses, string
        /// literals and the module version id. Many edits inside a C# method
        /// therefore keep it, and so do not start a Sharpy compile. It can
        /// change for some that do not matter (a body that calls something
        /// new), never the reverse. The whole file's hash when
        /// <paramref name="image"/> is not a managed DLL.
        /// </summary>
        public static string Identity(byte[] image)
        {
            try
            {
                return new SharpyAssemblyMetadata(image).HashMetadata();
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException || ex is ArgumentException)
            {
                return SharpyFingerprint.Hash(image);
            }
        }

        /// <summary>
        /// The simple names of the assemblies a DLL references. Empty when
        /// <paramref name="image"/> is not a managed DLL.
        /// </summary>
        public static List<string> ReferencedAssemblies(byte[] image)
        {
            try
            {
                return new SharpyAssemblyMetadata(image).ReadAssemblyRefs();
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException || ex is ArgumentException)
            {
                return new List<string>();
            }
        }

        private string HashMetadata()
        {
            var metadata = new byte[tableStream.Size + strings.Size + blobs.Size];
            Buffer.BlockCopy(image, tableStream.Start, metadata, 0, tableStream.Size);
            Buffer.BlockCopy(image, strings.Start, metadata, tableStream.Size, strings.Size);
            Buffer.BlockCopy(image, blobs.Start, metadata, tableStream.Size + strings.Size, blobs.Size);

            // Both tables start with an address, which moves with any method body.
            foreach (int table in new[] { MethodDefTable, FieldRvaTable })
            {
                int row = TableStart(table) - tableStream.Start;
                int rowSize = RowSize(table);

                for (int i = 0; i < rowCounts[table]; i++)
                {
                    Array.Clear(metadata, row, 4);
                    row += rowSize;
                }
            }

            return SharpyFingerprint.Hash(metadata);
        }

        private int TableStart(int table)
        {
            int start = tablesStart;

            for (int i = 0; i < table; i++)
            {
                start += rowCounts[i] * RowSize(i);
            }

            return start;
        }

        private List<string> ReadAssemblyRefs()
        {
            int row = TableStart(AssemblyRefTable);

            // Four version numbers, flags and the public key token come first.
            int nameColumn = 12 + ColumnSize("B");
            var names = new List<string>();

            for (int i = 0; i < rowCounts[AssemblyRefTable]; i++)
            {
                int name = ColumnSize("S") == 4 ? Int32(row + nameColumn) : UInt16(row + nameColumn);
                names.Add(NullTerminated(strings.Start + name));
                row += RowSize(AssemblyRefTable);
            }

            return names;
        }

        private int FileOffset(int rva, int sections, int sectionCount)
        {
            for (int i = 0; i < sectionCount; i++)
            {
                int section = sections + i * 40;
                int start = Int32(section + 12);

                if (rva >= start && rva < start + Int32(section + 16))
                {
                    return rva - start + Int32(section + 20);
                }
            }

            throw new ArgumentException("The RVA is in no section.");
        }

        private int RowSize(int table)
        {
            int size = 0;

            foreach (string column in Columns[table].Split(' '))
            {
                size += ColumnSize(column);
            }

            return size;
        }

        private int ColumnSize(string column)
        {
            switch (column)
            {
                case "2":
                    return 2;
                case "4":
                    return 4;
                case "S":
                    return (heapSizes & 1) != 0 ? 4 : 2;
                case "G":
                    return (heapSizes & 2) != 0 ? 4 : 2;
                case "B":
                    return (heapSizes & 4) != 0 ? 4 : 2;
            }

            // Four bytes once the largest target table no longer fits beside the tag.
            int[] index = Indexes[column];
            int largest = 0;

            for (int i = 1; i < index.Length; i++)
            {
                largest = Math.Max(largest, rowCounts[index[i]]);
            }

            return largest < 1 << (16 - index[0]) ? 2 : 4;
        }

        private int Int32(int offset)
        {
            return BitConverter.ToInt32(image, offset);
        }

        private int UInt16(int offset)
        {
            return BitConverter.ToUInt16(image, offset);
        }

        private string NullTerminated(int offset)
        {
            int end = Array.IndexOf(image, (byte)0, offset);
            return Encoding.UTF8.GetString(image, offset, end - offset);
        }
    }
}
