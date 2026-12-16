using System.Collections.Generic;
using IFZCoop.Net;

namespace IFZCoop.Game
{
    internal enum Tone { Normal, Good, Bad }

    /// <summary>The status line, progress line and log/chat lines shown in the window. Main thread only.</summary>
    internal sealed class StatusFeed
    {
        public string Status { get; private set; } = "Not connected.";
        public Tone Tone { get; private set; }
        public string Progress = "";
        public readonly List<string> Lines = new List<string>();
        public int Version { get; private set; }

        /// <summary>Show a status message. Also logged, unless the source already logged it.</summary>
        public void Set(string s, Tone tone = Tone.Normal, bool log = true)
        {
            if (tone == Tone.Normal && (s.StartsWith("Couldn't") || s.StartsWith("Disconnected") || s.StartsWith("The host refused") || s.Contains("failed")))
                tone = Tone.Bad;
            if (log) { if (tone == Tone.Bad) Log.Warn("[ui] " + s); else Log.Info("[ui] " + s); }
            Status = s; Tone = tone;
            Add("* " + s);
        }

        public void Add(string line)
        {
            Lines.Add(line);
            if (Lines.Count > 200) Lines.RemoveRange(0, Lines.Count - 200);
            Version++;
        }
    }
}
