using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace IFZCoop.Net
{
    /// <summary>
    /// Packs a save folder into one file and back. Format:
    ///   "IFZCPK1\0" | int32 fileCount | repeat { int32 pathBytes | UTF-8 relative path ('/' separated) | int64 length | bytes }
    /// The packed file is streamed in chunks and verified with SHA-256 on arrival.
    /// </summary>
    public static class SavePack
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("IFZCPK1\0");
        public const int MaxFiles = 20000;
        public const long MaxTotalBytes = 4L * 1024 * 1024 * 1024; // 4 GB
        private const int MaxPathChars = 240;

        /// <summary>Pack <paramref name="folder"/> into <paramref name="packFile"/>. Returns SHA-256 of the pack.</summary>
        public static byte[] Pack(string folder, string packFile, out long totalBytes)
        {
            folder = Path.GetFullPath(folder);
            var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Select(f => (full: f, rel: f.Substring(folder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                          .Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/')))
                .OrderBy(f => f.rel, StringComparer.Ordinal)
                .ToList();
            if (files.Count == 0) throw new InvalidOperationException("save folder is empty: " + folder);
            if (files.Count > MaxFiles) throw new InvalidOperationException($"save folder has {files.Count} files (max {MaxFiles})");
            foreach (var f in files)
            {
                string why = ValidateRelativePath(f.rel);
                if (why != null) throw new InvalidOperationException($"can't share '{f.rel}': {why}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(packFile)));
            using (var outFs = new FileStream(packFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bw = new BinaryWriter(outFs);
                bw.Write(Magic);
                bw.Write(files.Count);
                var buf = new byte[81920];
                foreach (var f in files)
                {
                    var pathBytes = Encoding.UTF8.GetBytes(f.rel);
                    bw.Write(pathBytes.Length);
                    bw.Write(pathBytes);
                    // Share read/write: the game may hold its own handles; we only read.
                    using (var inFs = new FileStream(f.full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        bw.Write(inFs.Length);
                        long left = inFs.Length;
                        while (left > 0)
                        {
                            int n = inFs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                            if (n <= 0) throw new IOException($"'{f.rel}' shrank while being packed — save again and retry");
                            bw.Write(buf, 0, n);
                            left -= n;
                        }
                    }
                }
                bw.Flush();
                totalBytes = outFs.Length;
            }
            if (totalBytes > MaxTotalBytes) throw new InvalidOperationException("save is larger than 4 GB");
            return HashFile(packFile);
        }

        public static byte[] HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return sha.ComputeHash(fs);
        }

        /// <summary>
        /// Unpack into a NEW folder <paramref name="destFolder"/> (must not exist). Everything is written to a
        /// sibling temp folder first and moved into place only if the whole pack is valid.
        /// </summary>
        public static int Unpack(string packFile, string destFolder)
        {
            destFolder = Path.GetFullPath(destFolder);
            if (Directory.Exists(destFolder) || File.Exists(destFolder))
                throw new IOException("destination already exists: " + destFolder);
            string temp = destFolder + ".incoming-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            Directory.CreateDirectory(temp);
            try
            {
                int count;
                using (var fs = new FileStream(packFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var br = new BinaryReader(fs);
                    var magic = br.ReadBytes(Magic.Length);
                    if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("not a save pack");
                    count = br.ReadInt32();
                    if (count <= 0 || count > MaxFiles) throw new InvalidDataException($"bad file count {count}");
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var buf = new byte[81920];
                    for (int i = 0; i < count; i++)
                    {
                        int pathLen = br.ReadInt32();
                        if (pathLen <= 0 || pathLen > MaxPathChars * 4) throw new InvalidDataException("bad path length");
                        string rel = Encoding.UTF8.GetString(br.ReadBytes(pathLen));
                        string why = ValidateRelativePath(rel);
                        if (why != null) throw new InvalidDataException($"rejected path '{rel}': {why}");
                        if (!seen.Add(rel)) throw new InvalidDataException($"duplicate path '{rel}'");
                        long len = br.ReadInt64();
                        if (len < 0 || len > fs.Length - fs.Position) throw new InvalidDataException($"bad length for '{rel}'");

                        string target = Path.GetFullPath(Path.Combine(temp, rel.Replace('/', Path.DirectorySeparatorChar)));
                        if (!target.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"path '{rel}' escapes the save folder");
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        using (var outFs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            long left = len;
                            while (left > 0)
                            {
                                int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                                if (n <= 0) throw new InvalidDataException("pack truncated");
                                outFs.Write(buf, 0, n);
                                left -= n;
                            }
                        }
                    }
                    if (fs.Position != fs.Length) throw new InvalidDataException("trailing data after last file");
                }
                Directory.Move(temp, destFolder);
                return count;
            }
            catch
            {
                try { Directory.Delete(temp, true); } catch { }
                throw;
            }
        }

        /// <summary>Returns null if OK, otherwise why the path is refused.</summary>
        public static string ValidateRelativePath(string rel)
        {
            if (string.IsNullOrEmpty(rel)) return "empty";
            if (rel.Length > MaxPathChars) return "too long";
            if (rel.StartsWith("/") || rel.Contains("\\") || rel.Contains(":")) return "must be a plain relative path";
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var seg in rel.Split('/'))
            {
                if (seg.Length == 0) return "empty folder name";
                if (seg == "." || seg == "..") return "'.' and '..' are not allowed";
                if (seg.EndsWith(".") || seg.EndsWith(" ")) return "names can't end with '.' or space";
                foreach (char c in seg)
                    if (c < 32 || Array.IndexOf(invalid, c) >= 0 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*')
                        return $"illegal character U+{(int)c:X4}";
                string stem = seg.Split('.')[0].ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                    (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
                    return "reserved Windows name";
            }
            return null;
        }
    }
}
