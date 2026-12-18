using MSCLoader;
using UnityEngine;

namespace MSCCoop
{
    public class CoopMod : Mod
    {
        public override string ID { get { return "MSCCoop"; } }
        public override string Name { get { return "MSC Coop (experimental)"; } }
        public override string Version { get { return CoopRuntime.ModVersion; } }
        public override string Author { get { return "MSCCoop"; } }
        public override string Description
        {
            get { return "Experimental co-op multiplayer over Steam. Contains AI-generated code (Claude)."; }
        }
        public override Game SupportedGames { get { return Game.MySummerCar; } }

        public override void ModSetup()
        {
            SetupFunction(Setup.OnMenuLoad, EnsureRuntime);
            SetupFunction(Setup.PostLoad, OnPostLoad);
        }

        void EnsureRuntime()
        {
            if (CoopRuntime.I != null) return;
            string dir = ModLoader.GetModSettingsFolder(this);
            Log.Init(dir);
            Sync.SaveSync.Init(dir);
            Dev.DevTest.RedirectSaves(dir); // before the runtime restores any pending save backup
            var go = new GameObject("MSCCoop");
            var rt = go.AddComponent<CoopRuntime>();
            rt.SettingsDir = dir;
            rt.AfterSetup();
            Log.Info("MSCCoop " + CoopRuntime.ModVersion + " started");
        }

        void OnPostLoad()
        {
            EnsureRuntime();
            CoopRuntime.I.OnGameLoaded();
        }
    }
}
