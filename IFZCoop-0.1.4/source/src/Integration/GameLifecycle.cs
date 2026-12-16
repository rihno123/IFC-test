using IFZCoop.Net;
using UnityEngine;

namespace IFZCoop.Game
{
    /// <summary>
    /// Samples the game's state (main menu / loading / in a campaign) twice a second on the main thread, caches it for
    /// the UI, and logs transitions so logs show what the game was doing when a connection problem happened.
    /// </summary>
    internal sealed class GameLifecycle
    {
        public enum Phase { Unknown, MainMenu, Loading, InGame }

        private float _nextSample;
        public Phase Current { get; private set; } = Phase.Unknown;
        public bool AtMainMenu => Current == Phase.MainMenu;
        public bool InGame => Current == Phase.InGame;

        public void Update()
        {
            if (Time.unscaledTime < _nextSample) return;
            _nextSample = Time.unscaledTime + 0.5f;
            var next = GameBridge.InGame ? Phase.InGame : GameBridge.AtMainMenu ? Phase.MainMenu : Phase.Loading;
            if (next == Current) return;
            Log.Info($"[game] {Current} -> {next}");
            Current = next;
        }
    }
}
