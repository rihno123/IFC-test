using System;
using System.IO;
using System.Text;

namespace IFZCoop.Net
{
    /// <summary>
    /// The mod's own log file with timestamps, safe to call from any thread.
    /// On open, the previous session's file is kept as "&lt;name&gt;.prev.log".
    /// </summary>
    public static class FileLog
    {
        private static readonly object Gate = new object();
        private static StreamWriter _w;

        public static string Path { get; private set; }

        public static void Open(string path)
        {
            lock (Gate)
            {
                try
                {
                    Close();
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    if (File.Exists(path))
                    {
                        string prev = System.IO.Path.ChangeExtension(path, ".prev.log");
                        try { if (File.Exists(prev)) File.Delete(prev); File.Move(path, prev); } catch { }
                    }
                    _w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                    Path = path;
                }
                catch
                {
                    _w = null; // logging must never break the mod
                }
            }
        }

        public static void Write(string level, string message)
        {
            lock (Gate)
            {
                if (_w == null) return;
                try
                {
                    foreach (var line in (message ?? "").Replace("\r\n", "\n").Split('\n'))
                        _w.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {line}");
                }
                catch { }
            }
        }

        public static void Close()
        {
            lock (Gate)
            {
                try { _w?.Dispose(); } catch { }
                _w = null;
            }
        }
    }
}
