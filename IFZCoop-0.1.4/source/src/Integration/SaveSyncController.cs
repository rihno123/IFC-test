using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using IFZCoop.Net;

namespace IFZCoop.Game
{
    /// <summary>
    /// Host: chooses and shares the save. Client: installs the received save (unpacking on a worker task) and loads it
    /// through the game when on the main menu. Main thread only, except the unpack task, which touches no Unity API.
    /// </summary>
    internal sealed class SaveSyncController
    {
        private readonly SessionController _sessions;
        private readonly StatusFeed _feed;
        private readonly CoopConfig _cfg;
        private readonly GameLifecycle _game;

        public List<GameBridge.SaveEntry> Saves { get; private set; } = new List<GameBridge.SaveEntry>();
        public int SaveIndex { get; private set; }
        public string SharedSavePath { get; private set; }
        public string ReceivedSaveFolder { get; private set; }

        private Task<string> _unpacking;
        private int _unpackTransferId;
        private ClientSession _unpackFor;

        public SaveSyncController(SessionController sessions, StatusFeed feed, CoopConfig cfg, GameLifecycle game)
        {
            _sessions = sessions; _feed = feed; _cfg = cfg; _game = game;
            sessions.HostStarted += OnHostStarted;
            sessions.ClientCreated += c => c.SaveReady += (id, name, path) => OnSaveReady(c, id, name, path);
        }

        public GameBridge.SaveEntry Selected => Saves.Count == 0 ? null : Saves[Math.Min(SaveIndex, Saves.Count - 1)];

        public void RefreshSaves()
        {
            Saves = GameBridge.ListSaves();
            string want = SharedSavePath ?? GameBridge.LastPlayedSave();
            int i = want == null ? -1 : Saves.FindIndex(s => string.Equals(s.Path, want, StringComparison.OrdinalIgnoreCase));
            SaveIndex = i >= 0 ? i : 0;
        }

        /// <summary>Move the &lt; save &gt; selector; while hosting the new choice is shared immediately.</summary>
        public void Cycle(int delta)
        {
            if (Saves.Count == 0) return;
            SaveIndex = (SaveIndex + delta + Saves.Count) % Saves.Count;
            SharedSavePath = Saves[SaveIndex].Path;
            if (_sessions.Hosting) Share(SharedSavePath);
        }

        public void ResendAfterSaving()
        {
            RefreshSaves();
            if (SharedSavePath != null) Share(SharedSavePath);
        }

        private void OnHostStarted(HostSession host)
        {
            RefreshSaves();
            if (Selected != null) Share(Selected.Path);
            else _feed.Set("No save found. Save your game, then pick it under Shared save.", Tone.Bad);
        }

        private void Share(string folder)
        {
            if (_sessions.Host == null) return;
            SharedSavePath = folder;
            _sessions.Host.ShareSave(folder, Path.GetFileName(folder));
        }

        private void OnSaveReady(ClientSession client, int transferId, string name, string packPath)
        {
            if (_unpacking != null) { _feed.Set("Still installing the previous save; the new one was skipped.", Tone.Bad); try { File.Delete(packPath); } catch { } return; }
            _feed.Progress = "Installing the received save…";
            string dest = GameBridge.NewReceivedSaveFolder(client.HostName, name);
            _unpackTransferId = transferId;
            _unpackFor = client;
            _unpacking = Task.Run(() =>
            {
                try { SavePack.Unpack(packPath, dest); return dest; }
                finally { try { File.Delete(packPath); } catch { } }
            });
        }

        public void Update()
        {
            if (_unpacking == null || !_unpacking.IsCompleted) return;
            var t = _unpacking; _unpacking = null; _feed.Progress = "";
            var client = _unpackFor; _unpackFor = null;
            if (t.IsFaulted)
            {
                string why = t.Exception?.GetBaseException().Message ?? "unknown error";
                _feed.Set("Couldn't install the received save: " + why, Tone.Bad);
                client?.ReportSaveResult(_unpackTransferId, false, why);
                return;
            }
            ReceivedSaveFolder = t.Result;
            client?.ReportSaveResult(_unpackTransferId, true, "installed");
            _feed.Set($"Save installed as '{Path.GetFileName(ReceivedSaveFolder)}'.", Tone.Good);
            if (_cfg.AutoLoad && _game.AtMainMenu) LoadReceived();
            else if (!_game.AtMainMenu) _feed.Set("Save installed. Go to the main menu, then press LOAD RECEIVED SAVE.", Tone.Good);
        }

        /// <summary>True if loading started (the window should close).</summary>
        public bool LoadReceived()
        {
            if (ReceivedSaveFolder == null) return false;
            if (GameBridge.TryLoadSave(ReceivedSaveFolder, out string err)) { _feed.Set("Loading the host's save…", Tone.Good); return true; }
            _feed.Set("Couldn't load the save: " + err, Tone.Bad);
            return false;
        }
    }
}
