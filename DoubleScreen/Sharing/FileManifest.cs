using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DoubleScreen.Sharing
{
    /// <summary>A transfer that could not go on. The message is shown to the user.</summary>
    public sealed class TransferException : Exception
    {
        public readonly bool Cancelled;
        public TransferException(string message, bool cancelled = false) : base(message) { Cancelled = cancelled; }
    }

    public sealed class FileEntry
    {
        /// <summary>Path below the folder it is pasted into, with backslashes.</summary>
        public string Name;
        public bool IsFolder;
        public FileAttributes Attributes;
        public long Size;
        public DateTime Modified; // UTC
        /// <summary>Where it is on the PC that has it. Never sent.</summary>
        public string Source;
    }

    /// <summary>Everything below the copied files and folders, at the moment of pasting. Folders come before their contents.</summary>
    public sealed class FileManifest
    {
        private const int MaxEntries = 100000;
        private const int MaxName = 259; // what Explorer can take from another program
        private const FileAttributes KeptAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive;

        public int Id;
        public readonly List<FileEntry> Entries = new List<FileEntry>();
        /// <summary>Symbolic links and junctions, which are left out.</summary>
        public int SkippedLinks;

        public static FileManifest Build(IEnumerable<string> paths)
        {
            var m = new FileManifest();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                string name = TopName(path), unique = name;
                // A search result can hold equally named files from different folders.
                for (int i = 2; !names.Add(unique); i++)
                    unique = Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name);
                m.Add(path, unique);
            }
            return m;
        }

        private static string TopName(string path)
        {
            string name = Path.GetFileName(path.TrimEnd('\\'));
            return string.IsNullOrEmpty(name) || name.EndsWith(":") ? "Drive " + path.Substring(0, 1) : name;
        }

        private void Add(string path, string name)
        {
            try
            {
                if (IsLink(path)) { SkippedLinks++; return; }
                FileAttributes a = File.GetAttributes(path);
                bool folder = (a & FileAttributes.Directory) != 0;
                if (name.Length > MaxName) throw new TransferException("The path is too long to copy: " + name);
                if (Entries.Count >= MaxEntries) throw new TransferException("More than " + MaxEntries + " files at once cannot be copied.");
                FileSystemInfo info = folder ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
                Entries.Add(new FileEntry
                {
                    Name = name, IsFolder = folder, Source = path, Attributes = a & KeptAttributes,
                    Size = folder ? 0 : ((FileInfo)info).Length, Modified = info.LastWriteTimeUtc
                });
                if (!folder) return;
                foreach (string child in Directory.GetFileSystemEntries(path)) Add(child, name + "\\" + Path.GetFileName(child));
            }
            catch (IOException ex) { throw new TransferException("Cannot read " + name + ": " + ex.Message); }
            catch (UnauthorizedAccessException) { throw new TransferException("No permission to read " + name + "."); }
        }

        /// <summary>
        /// Only real links. Cloud folders such as OneDrive are reparse points as well, but leaving those out would lose files.
        /// </summary>
        private static bool IsLink(string path)
        {
            const uint NameSurrogate = 0x20000000;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false;
            WIN32_FIND_DATA data;
            IntPtr find = FindFirstFile(path.TrimEnd('\\'), out data);
            if (find == new IntPtr(-1)) return false;
            FindClose(find);
            return (data.Reserved0 & NameSurrogate) != 0;
        }

        /// <summary>True if the other manifest lists exactly the same files in the same state.</summary>
        public bool SameAs(FileManifest other)
        {
            if (Entries.Count != other.Entries.Count || SkippedLinks != other.SkippedLinks) return false;
            for (int i = 0; i < Entries.Count; i++)
            {
                FileEntry a = Entries[i], b = other.Entries[i];
                if (a.Name != b.Name || a.IsFolder != b.IsFolder || a.Size != b.Size || (!a.IsFolder && a.Modified != b.Modified)) return false;
            }
            return true;
        }

        /// <summary>
        /// Deletes the listed files and folders for good, on the PC that has them. Goes by the list and never empties a folder
        /// as a whole, so a file that was added or changed in the last moment stays. Returns the first one left, or null.
        /// </summary>
        public FileEntry DeleteSources()
        {
            var left = new List<FileEntry>(Entries);
            left.Reverse(); // contents before their folder
            for (int attempt = 0; ; attempt++)
            {
                left.RemoveAll(DeleteSource);
                if (left.Count == 0) return null;
                if (attempt == 5) return left[0];
                Thread.Sleep(100); // a virus scanner or the search index may have it open for a moment
            }
        }

        private static bool DeleteSource(FileEntry e)
        {
            try
            {
                FileSystemInfo info = e.IsFolder ? (FileSystemInfo)new DirectoryInfo(e.Source) : new FileInfo(e.Source);
                if (!e.IsFolder && (((FileInfo)info).Length != e.Size || info.LastWriteTimeUtc != e.Modified)) return false;
                if ((info.Attributes & FileAttributes.ReadOnly) != 0) info.Attributes &= ~FileAttributes.ReadOnly;
                info.Delete(); // a folder only if it is empty
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public byte[] Encode()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(SkippedLinks);
                w.Write(Entries.Count);
                foreach (FileEntry e in Entries)
                {
                    w.Write(e.Name); w.Write(e.IsFolder); w.Write((int)e.Attributes); w.Write(e.Size); w.Write(e.Modified.Ticks);
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static FileManifest Decode(int id, byte[] data)
        {
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
                {
                    var m = new FileManifest { Id = id, SkippedLinks = r.ReadInt32() };
                    int count = r.ReadInt32();
                    if (count < 0 || count > MaxEntries) throw new InvalidDataException();
                    for (int i = 0; i < count; i++)
                    {
                        var e = new FileEntry
                        {
                            Name = r.ReadString(), IsFolder = r.ReadBoolean(), Attributes = (FileAttributes)r.ReadInt32() & KeptAttributes,
                            Size = r.ReadInt64(), Modified = new DateTime(r.ReadInt64(), DateTimeKind.Utc)
                        };
                        if (!IsSafeName(e.Name) || e.Size < 0) throw new TransferException("The other PC sent an invalid file name.");
                        m.Entries.Add(e);
                    }
                    return m;
                }
            }
            catch (TransferException) { throw; }
            catch (Exception) { throw new TransferException("The other PC sent a damaged file list."); }
        }

        /// <summary>
        /// Explorer creates whatever path it is given, so a name must never lead out of the folder that is pasted into.
        /// </summary>
        public static bool IsSafeName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxName) return false;
            foreach (string part in name.Split('\\'))
            {
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(" ") || part.EndsWith(".")) return false;
                if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false; // includes / and :
            }
            return true;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATA
        {
            public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindFirstFile(string path, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr find);
    }
}
