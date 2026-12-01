using Railroader.Modding;
using UnityEngine;

namespace ModUpdater
{
    // Entry point for Railroader's built-in mod loader (0.6+).
    // Lives at the Main Menu (not tied to world load) so players can check updates before loading a save.
    public sealed class ModEntry : IModEntryPoint
    {
        internal static IModLogger Log;

        private static GameObject _host;

        public void OnModLoad(IModContext context)
        {
            Log = context.Log;
            if (_host != null)
                return;

            _host = new GameObject("ModUpdater");
            Object.DontDestroyOnLoad(_host);
            _host.AddComponent<MainMenuHook>();
        }

        public void OnModUnload()
        {
            if (_host != null)
                Object.Destroy(_host);
            _host = null;
            Log = null;
        }
    }
}
