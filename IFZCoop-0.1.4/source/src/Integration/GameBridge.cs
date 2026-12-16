using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using IFZCoop.Net;
using Zenject;
using ZenjectExtensions.Installers;

namespace IFZCoop.Game
{
    /// <summary>
    /// Every call into the game lives here, so a game update that changes an API breaks one file.
    /// Uses only: SaveHandler.SavesDirPath / GetLastPlayedMapDirectory / LoadSaveInfoByDirPath / IsLoadingSave,
    /// SaveValidator.TryRun (resolved from Zenject's ProjectContext), GameInitializer.IsGameStarted.
    /// </summary>
    internal static class GameBridge
    {
        public sealed class SaveEntry
        {
            public string Path;
            public string Name;
            public DateTime LastWrite;
        }

        public static string SavesDir
        {
            get { try { return SaveHandler.SavesDirPath; } catch (Exception ex) { Log.Error("SavesDirPath failed: " + ex.Message); return null; } }
        }

        /// <summary>True when the player is on the main menu (not in a campaign and not loading one).</summary>
        public static bool AtMainMenu
        {
            get
            {
                try { return !GameInitializer.IsGameStarted && !SaveHandler.IsLoadingSave; }
                catch { return false; }
            }
        }

        public static bool InGame
        {
            get { try { return GameInitializer.IsGameStarted; } catch { return false; } }
        }

        /// <summary>Save folders, newest first. Ignores our own temp folders.</summary>
        public static List<SaveEntry> ListSaves()
        {
            var list = new List<SaveEntry>();
            string dir = SavesDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return list;
            foreach (var d in Directory.GetDirectories(dir))
            {
                string name = System.IO.Path.GetFileName(d);
                if (name.StartsWith(".") || name.Contains(".incoming-")) continue;
                DateTime newest = Directory.GetLastWriteTimeUtc(d);
                try
                {
                    foreach (var f in Directory.GetFiles(d)) { var t = File.GetLastWriteTimeUtc(f); if (t > newest) newest = t; }
                }
                catch { }
                list.Add(new SaveEntry { Path = d, Name = name, LastWrite = newest });
            }
            return list.OrderByDescending(s => s.LastWrite).ToList();
        }

        /// <summary>The save the game considers last played, if it still exists.</summary>
        public static string LastPlayedSave()
        {
            try
            {
                string p = SaveHandler.GetLastPlayedMapDirectory();
                if (string.IsNullOrEmpty(p)) return null;
                if (!System.IO.Path.IsPathRooted(p) && SavesDir != null) p = System.IO.Path.Combine(SavesDir, p);
                return Directory.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        /// <summary>A new, unused folder name inside the saves folder for a received save.</summary>
        public static string NewReceivedSaveFolder(string hostName, string saveName)
        {
            string stem = $"Coop - {Safe(hostName)} - {Safe(saveName)} - {DateTime.Now:yyyy-MM-dd HHmm}";
            string path = System.IO.Path.Combine(SavesDir, stem);
            for (int i = 2; Directory.Exists(path) || File.Exists(path); i++)
                path = System.IO.Path.Combine(SavesDir, stem + " (" + i + ")");
            return path;
        }

        private static string Safe(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_') sb.Append(c);
            string r = sb.ToString().Trim();
            if (r.Length > 32) r = r.Substring(0, 32).Trim();
            return r.Length == 0 ? "save" : r;
        }

        /// <summary>Load a save folder the same way the game's own Load menu does. Main menu only.</summary>
        public static bool TryLoadSave(string folder, out string error)
        {
            error = null;
            try
            {
                if (!AtMainMenu) { error = "go back to the main menu first"; return false; }
                if (!Directory.Exists(folder)) { error = "save folder not found"; return false; }
                var info = SaveHandler.LoadSaveInfoByDirPath(folder);
                if (info == null) { error = "the game couldn't read this save's info file"; return false; }
                if (!ProjectContext.HasInstance) { error = "game not ready yet"; return false; }
                var validator = ProjectContext.Instance.Container.Resolve<SaveValidator>();
                validator.TryRun(folder, info);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("loading save failed: " + ex);
                error = ex.Message;
                return false;
            }
        }
    }
}
